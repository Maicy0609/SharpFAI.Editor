using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SharpFAI.Editor.Inspector;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.Storage;
using SharpFAI.Editor.Timing;
using SharpFAI.Player.Engine;
using SharpFAI.Player.Engine.Events;
using SharpFAI.Serialization;
using SharpFAI.Util;

namespace SharpFAI.Editor.Chart;

internal sealed partial class EditorDocument
{
    private readonly Level _level;
    private BranchWorkspaceData? _branchWorkspace;
    private readonly bool _branchDocument;
    private readonly JArray _angles;
    private readonly JArray _actions;
    private readonly JArray _decorations;
    // Most occupied floors have one action. Allocate a list only for multiple actions on a floor.
    private readonly Dictionary<int, object> _eventsByFloor = [];
    private readonly List<Edit> _edits = [];
    private int _revision;
    private int _savedRevision;
    private const string TimeSignatureKey = "sharpFaiTimeSignatures";
    private readonly record struct Edit(Action Redo, Action Undo, bool Events, JObject? Effect = null,
        object? Group = null, bool SettingsOnly = false, bool EditorOnly = false,
        ValueChange? Value = null, TileInsertion? Insertion = null,
        LevelRenderer.EditorEventAppend? EventAppend = null, bool DecorationList = false, int TailRemoval = 0);
    private sealed record ValueChange(JObject Target, string Name, JToken? Before, JToken? After);
    private sealed record TileInsertion(int Floor, double[] Angles, bool MovesEvents);
    private readonly record struct PlaybackChange(int Version, TileInsertion? Insertion,
        LevelRenderer.EditorEventAppend? EventAppend, int TailRemoval);
    private int _lastChartChange;
    private int _lastNonTileEditChange;
    private int _lastNonAppendChange;
    private int _lastUnpatchableChange;
    private readonly List<PlaybackChange> _playbackPatches = [];
    private FloorAnchorIndex? _floorNumbers;
    private TileReferenceIndex? _tileReferences;
    private readonly Dictionary<JObject, int> _effectChanges = new(ReferenceEqualityComparer.Instance);
    private int _lastFullPlaybackChange;

    public EditorDocument(string? path = null)
        : this(path, compactTwirls: true) { }

    internal EditorDocument(string? path, bool compactTwirls)
        : this(path, Load(path, compactTwirls)) { }

    private sealed record LoadResult(Level Level, BranchWorkspaceData? Branches);

    private EditorDocument(string? path, LoadResult loaded)
        : this(path, loaded.Level, loaded.Branches, branchDocument: false) { }

    private static LoadResult Load(string? path, bool compactTwirls)
    {
        if (path is null)
            return new(Level.CreateNewLevel(), null);
        Level outer = new(path, compactTwirls);
        BranchWorkspaceData? branches = BranchWorkspaceData.TryRead(outer.root);
        return branches is null
            ? new(outer, null)
            : new(ToLevel(branches.MainSource), branches);
    }

    private static Level ToLevel(JObject root) =>
        // Adding attached tokens to the new Level clones them directly, avoiding
        // JsonSerializer's Dictionary conversion and its intermediate objects.
        new(root.Properties().ToDictionary(field => field.Name, field => (object)field.Value));

    private EditorDocument(string? path, Level level, BranchWorkspaceData? branches = null,
        bool branchDocument = false)
    {
        Path = path is null ? null : System.IO.Path.GetFullPath(path);
        _level = level;
        _branchWorkspace = branches;
        _branchDocument = branchDocument;
        _angles = EnsureArray("angleData");
        _actions = EnsureArray("actions");
        _decorations = EnsureArray("decorations");
        if (_level.root["settings"] is not JObject)
            _level.root["settings"] = new JObject();
        Settings = (JObject)_level.root["settings"]!;
        TimeSignatures = EditorTimeSignatures.Read(_level.root[TimeSignatureKey]);
        foreach (JObject action in _actions.OfType<JObject>())
        {
            if (Type(action) == "SetFilterAdvanced" && action["filterProperties"] is JValue { Type: JTokenType.String } encoded &&
                CameraFilterEvent.ParseFilterProperties(encoded) is { } properties)
                action["filterProperties"] = properties;
        }
        IndexEvents();
    }

    internal static EditorDocument FromRoot(string? path, JObject root, bool branchDocument = false)
    {
        // Both TryRead and ToLevel own their copies; cloning the outer graph here
        // would duplicate every branch before those readers even start.
        BranchWorkspaceData? branches = BranchWorkspaceData.TryRead(root);
        return branches is null
            ? new(path, ToLevel(root), null, branchDocument)
            : new(path, ToLevel(branches.MainSource), branches, branchDocument);
    }

    internal static EditorDocument CreateBranchDocument(string? path, JObject root) =>
        FromRoot(path, root, branchDocument: true);

    public string? Path { get; private set; }
    public bool Modified => _savedRevision != _revision;
    internal void MarkSaved() => _savedRevision = _revision;
    public bool CanUndo => _revision > 0;
    public bool CanRedo => _revision < _edits.Count;
    public int ChangeVersion { get; private set; }
    public int PlaybackVersion { get; private set; }
    public int DecorationListVersion { get; private set; }
    public JObject Settings { get; }
    public EditorTimeSignatures TimeSignatures { get; private set; }
    public JArray Decorations => _decorations;
    internal IEnumerable<JToken> ActionTokens => _actions;
    public int LastFloor => _angles.Count;
    public bool IsLargeChart => LastFloor >= 10_000 || _actions.Count + _decorations.Count >= 10_000;
    public double IncomingAngle(int floor)
    {
        if (floor <= 0 || _angles.Count == 0)
            return 0;
        int index = Math.Clamp(floor - 1, 0, _angles.Count - 1);
        double angle = 0;
        int spins = 0;
        for (; index >= 0; index--)
        {
            angle = _angles[index]!.Value<double>();
            if (angle != 999)
                return (angle + spins * 180) % 360;
            spins++;
        }
        return spins * 180 % 360;
    }
    public IReadOnlyList<JObject> Events(int floor)
    {
        return _eventsByFloor.GetValueOrDefault(floor) switch
        {
            JObject single => [single],
            JRaw packed => [MaterializeSingle(packed, floor)],
            List<JToken> multiple => MaterializeGroup(multiple, floor),
            _ => [],
        };
    }

    internal (int SetSpeed, int Twirl) FloorAntennaEvents(int floor)
    {
        int speed = 0, twirl = 0;
        switch (_eventsByFloor.GetValueOrDefault(floor))
        {
            case List<JToken> group:
                foreach (var item in group) Add(item);
                break;
            case { } item:
                Add((JToken)item);
                break;
        }
        return (speed, twirl);

        void Add(JToken item)
        {
            if (TwirlEventToken.TryGetFloor(item, out _))
            {
                twirl++;
                return;
            }
            if (item is not JObject action || !IsActiveFloorEvent(action)) return;
            switch (Type(action))
            {
                case "SetSpeed": speed++; break;
                case "Twirl": twirl++; break;
            }
        }
    }

    internal bool CopyAntennaTimingActions(int floor, List<(string Type, double Duration)> actions)
    {
        actions.Clear();
        if (!_eventsByFloor.TryGetValue(floor, out var indexed)) return false;
        if (indexed is List<JToken> group)
        {
            foreach (var item in group) Add(item);
        }
        else Add((JToken)indexed);
        return true;

        void Add(JToken item)
        {
            if (item is JRaw && TwirlEventToken.TryGetFloor(item, out _))
            {
                actions.Add(("Twirl", 0));
                return;
            }
            if (item is not JObject action) return;
            string type = Type(action);
            if (!FloorTimingEvents.Contains(type) || !IsActiveFloorEvent(action)) return;
            double duration = type == "Pause" ? 1 : 0;
            if (type is "Pause" or "Hold" && action["duration"] is JValue value)
            {
                if (value.Type is JTokenType.Integer or JTokenType.Float) duration = value.Value<double>();
                else if (value.Value is string text && double.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double parsed)) duration = parsed;
            }
            actions.Add((type, duration));
        }
    }

    internal static bool IsActiveFloorEvent(JObject action)
    {
        var active = ((string?)action["active"]).AsSpan().Trim();
        return !active.Equals("false", StringComparison.OrdinalIgnoreCase) &&
            !active.Equals("disabled", StringComparison.OrdinalIgnoreCase) && !active.SequenceEqual("0");
    }

    // A null type means no editor marker; an empty type means a mix of event types.
    internal string? FloorEventIcon(int floor)
    {
        if (!_eventsByFloor.TryGetValue(floor, out var events))
            return null;
        if (events is JObject single)
        {
            string type = Type(single);
            return single["active"] is JValue { Value: false } || type is "" or "SetFloorIcon" ? null : type;
        }
        if (events is not List<JToken> group)
            return null;

        string? first = null;
        bool mixed = false, checkpoint = false;
        foreach (JToken item in group)
        {
            if (item is JRaw) return null; // Compact twirls already have a track icon.
            if (item is not JObject action || action["active"] is JValue { Value: false }) continue;
            string type = Type(action);
            if (type == "SetFloorIcon") return null;
            if (type.Length == 0) continue;
            checkpoint |= type == "Checkpoint";
            first ??= type;
            mixed |= type != first;
        }
        return checkpoint ? "Checkpoint" : mixed ? "" : first;
    }

    private JObject[] MaterializeGroup(List<JToken> group, int floor)
    {
        var items = new JObject[group.Count];
        for (int i = 0; i < items.Length; i++)
        {
            items[i] = Materialize(group[i], floor);
            group[i] = items[i];
        }
        return items;
    }

    private JObject MaterializeSingle(JRaw item, int floor)
    {
        var action = Materialize(item, floor);
        _eventsByFloor[floor] = action;
        return action;
    }

    private JObject Materialize(JToken item, int floor)
    {
        if (item is JObject action) return action;
        JObject twirl = TwirlEventToken.Materialize(floor);
        item.Replace(twirl);
        // A pending undo may still hold the original anchor.
        item.AddAnnotation(twirl);
        if (_floorNumbers?.TryGetValue(floor, out var numbers) == true)
        {
            int index = numbers.FindIndex(number => ReferenceEquals(number, item));
            if (index >= 0) numbers[index] = (JValue)twirl["floor"]!;
        }
        return twirl;
    }

    private IEnumerable<JObject> NonPackedEvents(int floor) => _eventsByFloor.GetValueOrDefault(floor) switch
    {
        JObject action => [action],
        List<JToken> actions => actions.OfType<JObject>(),
        _ => [],
    };

    public static int Floor(JObject value) => value.Value<int?>("floor") ?? 0;
    public static string Type(JObject value) => value.Value<string>("eventType") ?? "";

    public void SetTimeSignature(double beat, TimeSignature? signature, double? timelineBpm = null)
    {
        var before = TimeSignatures;
        var after = before.WithChange(beat, signature, timelineBpm);
        if (before.Changes.SequenceEqual(after.Changes))
            return;
        JToken? previous = _level.root[TimeSignatureKey]?.DeepClone();
        JToken? next = after.Write();
        Apply(new(() => Write(after, next), () => Write(before, previous), Events: false, EditorOnly: true));

        void Write(EditorTimeSignatures value, JToken? data)
        {
            TimeSignatures = value;
            if (data is null)
                _level.root.Remove(TimeSignatureKey);
            else
                _level.root[TimeSignatureKey] = data.DeepClone();
        }
    }

    public void Set(JObject target, string name, JToken? value, object? group = null)
    {
        JToken? before = target[name]?.DeepClone();
        if (JToken.DeepEquals(before, value))
            return;
        bool isEffect = name is not ("floor" or "eventType") &&
            (ReferenceEquals(target.Parent, _actions) || ReferenceEquals(target.Parent, _decorations)) &&
            LevelRenderer.SupportsEditorEffect(Type(target));
        JToken? after = value?.DeepClone();
        Apply(new(() => Write(after), () => Write(before), name == "floor" && ReferenceEquals(target.Parent, _actions),
            isEffect ? target : null, group, SettingsOnly: ReferenceEquals(target, Settings),
            Value: new(target, name, before, after), DecorationList: ReferenceEquals(target.Parent, _decorations)));

        void Write(JToken? token)
        {
            if (name is "startTile" or "endTile" || name == "relativeTo" && Type(target) == "PositionTrack" || name == "eventType")
                _tileReferences = null;
            if (token is null)
                target.Remove(name);
            else
                target[name] = token.DeepClone();
        }
    }

    public bool CanInsertTiles(int floor, ReadOnlySpan<double> angles) =>
        floor >= 0 && floor <= LastFloor && !angles.IsEmpty && (floor != 0 || angles[0] != 999);

    internal void SetEnabledEventField(JObject target, string field, JValue value, object? group)
    {
        var oldValue = target[field]?.DeepClone();
        var oldDisabled = (JObject?)((target["disabled"] as JObject)?.DeepClone());
        var newDisabled = (JObject?)oldDisabled?.DeepClone();
        if (newDisabled?[field] is JValue { Value: true }) newDisabled.Remove(field);
        if (JToken.DeepEquals(oldValue, value) && JToken.DeepEquals(oldDisabled, newDisabled)) return;

        Apply(new(() => Write(value, newDisabled), () => Write(oldValue, oldDisabled), false, target, group));

        void Write(JToken? fieldValue, JObject? disabled)
        {
            if (fieldValue is null) target.Remove(field);
            else target[field] = fieldValue.DeepClone();
            if (disabled is not null) target["disabled"] = disabled.DeepClone();
        }
    }

    public void InsertTiles(int floor, double[] angles)
    {
        if (CanInsertTiles(floor, angles))
            Apply(CreateTileInsertion(floor, angles, [], [], null));
    }

    internal double OutgoingAngle(int floor)
    {
        if (floor < 0 || floor > LastFloor)
            return 0;
        if (floor < _angles.Count)
        {
            double angle = _angles[floor]!.Value<double>();
            if (angle != 999)
                return (angle % 360 + 360) % 360;
        }
        return (IncomingAngle(floor) + 180 + 360) % 360;
    }

    private (int Version, int Floor, double Bpm)? _lastBpm;

    internal double BpmAt(int floor)
    {
        // The frequency tool requests the same preview every frame.
        if (_lastBpm is { } cached && cached.Version == ChangeVersion && cached.Floor == floor)
            return cached.Bpm;

        double current = Settings["bpm"]?.Value<double?>() is > 0 and double bpm ? bpm : 120;
        // Edits can append earlier floors. Keep file order only for ties, as playback does.
        foreach (JObject action in _actions.OfType<JObject>()
                     .Where(item => Type(item) == "SetSpeed" && Floor(item) <= floor && IsActiveFloorEvent(item))
                     .OrderBy(Floor)
                     .ThenBy(item => item.Value<double?>("angleOffset") ?? 0))
        {
            string type = action.Value<string>("speedType") ?? "Bpm";
            if (type.Equals("Multiplier", StringComparison.OrdinalIgnoreCase))
            {
                current *= action["bpmMultiplier"]?.Value<double?>() is > 0 and double factor ? factor : 1;
            }
            else if (action["beatsPerMinute"]?.Value<double?>() is > 0 and double absoluteBpm)
            {
                current = absoluteBpm;
            }
        }
        _lastBpm = (ChangeVersion, floor, current);
        return current;
    }

    internal bool InsertFrequencyTrack(int floor, double[] angles, double speedBpm, double? correctionBpm)
    {
        if (!CanInsertTiles(floor, angles) || !double.IsFinite(speedBpm) || speedBpm <= 0)
            return false;
        int correctionFloor = floor + angles.Length - 1;
        JObject speed = SetSpeedEvent(floor, correctionFloor == floor && correctionBpm is { } corrected
            ? corrected : speedBpm);
        JObject? correction = correctionFloor != floor && correctionBpm is { } correctionValue &&
            double.IsFinite(correctionValue) && correctionValue > 0
                ? SetSpeedEvent(correctionFloor, correctionValue)
                : null;
        var removed = _actions.Select((item, index) => (Item: item, Index: index))
            .Where(entry => entry.Item is JObject action && Type(action) == "SetSpeed" && Floor(action) == floor)
            .ToArray();
        Edit insertion = CreateTileInsertion(floor, angles, [], [], null);
        Apply(new(
            () =>
            {
                insertion.Redo();
                foreach (var (item, _) in removed)
                    CurrentAction(item).Remove();
                AddAction(speed);
                if (correction is not null)
                    AddAction(correction);
                IndexEvents();
                _floorNumbers = null;
            },
            () =>
            {
                correction?.Remove();
                speed.Remove();
                foreach (var (item, index) in removed)
                    _actions.Insert(index, CurrentAction(item));
                IndexEvents();
                _floorNumbers = null;
                insertion.Undo();
                _floorNumbers = null;
            },
            true,
            Insertion: insertion.Insertion,
            DecorationList: insertion.DecorationList));
        bool speedApplied = Events(floor).Any(item => ReferenceEquals(item, speed));
        bool correctionApplied = correction is null ||
            Events(correctionFloor).Any(item => ReferenceEquals(item, correction));
        if (speedApplied && correctionApplied)
            return true;
        Undo();
        return false;
    }

    private static JObject SetSpeedEvent(int floor, double bpm) => new()
    {
        ["floor"] = floor,
        ["eventType"] = "SetSpeed",
        ["speedType"] = "Bpm",
        ["beatsPerMinute"] = bpm,
        ["bpmMultiplier"] = 1,
        ["angleOffset"] = 0
    };

    public sealed record TileClipboard(double[] Angles, JObject[] Actions, JObject[] Decorations,
        int SourceFirst, int SourceLastFloor)
    {
        public bool IsSingle => Angles.Length == 1;
    }

    public TileClipboard CopyTiles(int first, int last)
    {
        int firstAngle = Math.Max(0, first - 1);
        var angles = _angles.Skip(firstAngle).Take(last - firstAngle).Values<double>();
        return new(first == 0 ? [0, .. angles] : [.. angles], CopyRange(_actions, first, last),
            CopyRange(_decorations, first, last, tileRelativeOnly: true), first, LastFloor);
    }

    public IEnumerable<JObject> ActionsOfType(string type) =>
        _actions.OfType<JObject>().Where(item => Type(item) == type);

    public bool IsReversedAt(int floor)
    {
        bool reversed = false;
        foreach (var item in _actions)
            if (TwirlEventToken.TryGetFloor(item, out int anchor) ? anchor <= floor :
                item is JObject action && Type(action) == "Twirl" && Floor(action) <= floor &&
                (!bool.TryParse(action["active"]?.ToString(), out bool active) || active))
                reversed = !reversed;
        return reversed;
    }

    private static JObject[] CopyRange(JArray source, int first, int last, bool tileRelativeOnly = false)
    {
        List<JObject> copies = [];
        foreach (JToken item in source)
        {
            if (!TryReadFloor(item, out int floor) || floor < first || floor > last) continue;
            if (item is JObject action)
            {
                if (tileRelativeOnly && !IsTileDecoration(action)) continue;
                var copy = (JObject)action.DeepClone();
                copy["floor"] = floor - first;
                copies.Add(copy);
            }
            else
                copies.Add(TwirlEventToken.Materialize(floor - first));
        }
        return copies.ToArray();
    }

    private static bool IsTileDecoration(JObject item) => item.Value<string>("relativeTo") == "Tile";

    private static bool TryReadFloor(JToken item, out int floor)
    {
        if (item is JObject action)
        {
            floor = Floor(action);
            return true;
        }
        return TwirlEventToken.TryGetFloor(item, out floor);
    }

    public int? PasteTiles(int first, int last, TileClipboard clipboard, bool includeDecorations, EditorCatalog? catalog = null)
    {
        if (first < 0 || first > last || last > LastFloor)
            return null;
        if (clipboard.IsSingle)
            return PasteTileContents(first, last, clipboard, includeDecorations, overwrite: true, catalog: catalog) ? last : null;

        bool replace = first != last;
        int floor = replace ? first - 1 : first;
        if (!CanInsertTiles(floor, clipboard.Angles) ||
            (clipboard.Angles[0] != 999 && SameDirection(clipboard.Angles[0], IncomingAngle(floor) + 180)))
            return null;

        // Main-track pastes retain all events; branches only add timing events to inserted floors.
        if (IsBranchDocument)
            clipboard = clipboard with { Actions = clipboard.Actions.Where(item =>
                BranchEventRules.AllowsEventType(true, Type(item))).ToArray() };
        JObject[] decorations = includeDecorations && !IsBranchDocument ? clipboard.Decorations : [];
        if (replace)
            ReplaceTiles(first, last, clipboard, decorations);
        else
            Apply(CreateTileInsertion(floor, clipboard.Angles, clipboard.Actions, decorations, clipboard));
        return floor + clipboard.Angles.Length;
    }

    private void ReplaceTiles(int first, int last, TileClipboard clipboard, JObject[] decorations)
    {
        int floor = first - 1;
        Edit deletion = CreateTileDeletion(first, last);
        Edit? insertion = null;
        Apply(new(
            () =>
            {
                deletion.Redo();
                IndexEvents();
                _floorNumbers = null;
                _tileReferences = null;
                insertion ??= CreateTileInsertion(floor, clipboard.Angles, clipboard.Actions, decorations, clipboard);
                insertion.Value.Redo();
            },
            () =>
            {
                insertion!.Value.Undo();
                deletion.Undo();
            }, true, DecorationList: true));
    }

    private Edit CreateTileInsertion(int floor, double[] angles, JObject[] actions, JObject[] decorations, TileClipboard? clipboard)
    {
        int oldLast = LastFloor;
        var speedCurves = RemapSpeedCurves(target => target > floor ? target + angles.Length : target);
        BranchTrack[]? branchesBefore = CaptureBranches();
        BranchTrack[]? branchesAfter = branchesBefore?.Select(branch => branch with
        {
            AnchorFloor = BranchAnchorRemapper.AnchorAfterInsert(branch.AnchorFloor, floor, angles.Length),
        }).ToArray();
        bool branchMoves = branchesBefore?.Any(branch => branch.AnchorFloor > floor) == true;
        var references = ReferenceChanges(oldLast, oldLast + angles.Length,
            target => target > floor ? target + angles.Length : target, insertionFloor: floor);
        var anchors = _floorNumbers ??= IndexFloorNumbers();
        int[] movedFloors = anchors.After(floor);
        JValue[] values = angles.Select(angle => new JValue(angle)).ToArray();
        var events = actions.Select(AtDestination).ToArray();
        var objects = decorations.Select(AtDestination).ToArray();
        return new(
            () =>
            {
                InsertAngles(_angles, floor, values);
                ShiftFloorAnchors(movedFloors, values.Length);
                WriteReferences(references, true);
                RestoreBranches(branchesAfter);
                RestoreSpeedCurves(speedCurves?.After);
                _tileReferences?.RecordReferenceMoves(references);
                foreach (var item in events) AddAction(item);
                foreach (var item in objects) _decorations.Add(item);
            },
            () =>
            {
                for (int i = values.Length - 1; i >= 0; i--) _angles.RemoveAt(floor + i);
                foreach (var item in events) RemoveAction(item);
                foreach (var item in objects) item.Remove();
                ShiftFloorAnchors(movedFloors.Select(value => value + values.Length).ToArray(), -values.Length);
                WriteReferences(references, false);
                RestoreBranches(branchesBefore);
                RestoreSpeedCurves(speedCurves?.Before);
            },
            false, Insertion: clipboard is null
                ? new(floor, (double[])angles.Clone(), movedFloors.Length != 0 || references.Length != 0 ||
                    branchMoves) : null,
            DecorationList: movedFloors.Length != 0 || decorations.Length != 0);

        JObject AtDestination(JObject item) => CopyAtFloor(item, floor + 1, clipboard, oldLast);
    }

    private static JObject CopyAtFloor(JObject item, int firstFloor, TileClipboard? clipboard, int lastFloor)
    {
        JObject copy = (JObject)item.DeepClone();
        copy["floor"] = clipboard is null ? firstFloor : firstFloor + Floor(item);
        if (clipboard is null)
            return copy;

        int inserted = clipboard.Angles.Length;
        foreach (string key in TileReferenceKeys(copy))
        {
            if (copy[key] is not JArray { Count: >= 2 } reference ||
                reference[1]!.Value<string>() is not ("Start" or "End")) continue;

            bool end = reference[1]!.Value<string>() == "End";
            int target = reference[0]!.Value<int>() + (end ? clipboard.SourceLastFloor : 0);
            int relative = target - clipboard.SourceFirst;
            if (relative >= 0 && relative < inserted) target = firstFloor + relative;
            else if (target >= firstFloor) target += inserted;
            reference[0] = target - (end ? lastFloor + inserted : 0);
        }
        return copy;
    }

    public void DeleteTiles(int first, int last)
    {
        if (first < 1 || last > LastFloor || first > last)
            return;
        Apply(CreateTileDeletion(first, last));
    }

    private Edit CreateTileDeletion(int first, int last)
    {
        int count = last - first + 1;
        int newLast = LastFloor - count;
        var speedCurves = RemapSpeedCurves(target => target > last ? target - count :
            target >= first ? Math.Min(first, newLast) : target);
        BranchTrack[]? branchesBefore = CaptureBranches();
        BranchTrack[]? branchesAfter = branchesBefore?.Select(branch =>
        {
            var (floor, valid) = BranchAnchorRemapper.AnchorAfterDelete(branch.AnchorFloor, first, last);
            return branch with { AnchorFloor = floor, AnchorValid = branch.AnchorValid && valid };
        }).ToArray();
        var references = ReferenceChanges(LastFloor, newLast,
            target => target > last ? target - count : target >= first ? Math.Min(first, newLast) : target,
            insertionFloor: first - 1);
        JToken[] angles = new JToken[count];
        for (int i = 0; i < count; i++) angles[i] = _angles[first - 1 + i]!;
        if (last == LastFloor && speedCurves is null && branchesBefore is null && references.Length == 0 &&
            !(_floorNumbers ??= IndexFloorNumbers()).HasAfter(first - 1))
        {
            return new(() => RemoveTailAngles(_angles, count), () => { foreach (var angle in angles) _angles.Add(angle); },
                false, TailRemoval: count);
        }
        var moved = AnchorsAfter(last);
        var removed = _actions.Select((token, index) => (token, index))
            .Where(entry => TryReadFloor(entry.token, out int floor) && floor >= first && floor <= last).ToArray();
        var attached = _decorations.OfType<JObject>().Where(item => Floor(item) >= first && Floor(item) <= last)
            .Select(item => (Item: (JToken)item, Floor: Floor(item))).ToArray();
        var modEvents = ModEvents;
        var removedMods = modEvents?.Select((item, index) => (Item: item, Index: index))
            .Where(entry => entry.Item is JObject item && item["anchor"] is JObject anchor && TryReadFloor(anchor, out int floor) &&
                floor >= first && floor <= last).ToArray() ?? [];
        return new(
            () =>
            {
                for (int i = last - 1; i >= first - 1; i--) _angles.RemoveAt(i);
                foreach (var (item, _) in removed)
                    CurrentAction(item).Remove();
                foreach (var (item, _) in removedMods) item.Remove();
                foreach (var (item, _) in attached)
                    item["floor"] = first - 1;
                MoveAnchors(moved, -count);
                WriteReferences(references, true);
                RestoreBranches(branchesAfter);
                RestoreSpeedCurves(speedCurves?.After);
            },
            () =>
            {
                for (int i = 0; i < count; i++) _angles.Insert(first - 1 + i, angles[i]);
                foreach (var (item, index) in removed)
                    _actions.Insert(index, CurrentAction(item));
                foreach (var (item, index) in removedMods) modEvents!.Insert(index, item);
                MoveAnchors(attached, 0);
                MoveAnchors(moved, 0);
                WriteReferences(references, false);
                RestoreBranches(branchesBefore);
                RestoreSpeedCurves(speedCurves?.Before);
            }, true, DecorationList: true);
    }

    public void TransformTiles(int first, int last, Func<double, double> transform, TrackTransform? eventTransform = null)
    {
        int start = Math.Max(0, first - 1);
        var changes = _angles.Skip(start).Take(last - start).OfType<JValue>()
            .Select(item => (Item: item, Angle: item.Value<double>())).Where(entry => entry.Angle != 999)
            .Select(entry => (entry.Item, Original: entry.Angle, Updated: (transform(entry.Angle) % 360 + 360) % 360))
            .Where(entry => entry.Original != entry.Updated).ToArray();
        var eventChanges = eventTransform is { } operation
            ? TrackEventTransforms(first, last, operation).ToArray() : [];
        if (changes.Length != 0 || eventChanges.Length != 0)
            Apply(new(() => Write(true), () => Write(false), false));

        void Write(bool redo)
        {
            foreach (var (item, original, updated) in changes)
                item.Value = redo ? updated : original;
            foreach (var (item, key, original, updated) in eventChanges)
                item[key] = redo ? updated : original;
        }
    }

    private IEnumerable<(JObject Item, string Key, JArray Original, JArray Updated)> TrackEventTransforms(
        int first, int last, TrackTransform transform)
    {
        for (int floor = first; floor <= last; floor++)
        foreach (JObject item in NonPackedEvents(floor))
        {
            string? key = Type(item) switch
            {
                "MoveTrack" or "PositionTrack" => "positionOffset",
                "MoveCamera" => "position",
                _ => null,
            };
            if (key is null || item[key] is not JArray { Count: 2 } vector ||
                !TryReadAxis(vector[0], out double? x) || !TryReadAxis(vector[1], out double? y))
                continue;
            var next = transform.Position(x, y);
            if (next != (x, y))
                yield return (item, key, vector, new JArray(new JValue(next.X), new JValue(next.Y)));
        }

        static bool TryReadAxis(JToken? token, out double? value)
        {
            value = null;
            if (token?.Type == JTokenType.Null)
                return true;
            if (token?.Type is not (JTokenType.Float or JTokenType.Integer))
                return false;
            value = token.Value<double>();
            return double.IsFinite(value.Value);
        }
    }

    public bool CanAddEvent(int floor, string type) =>
        BranchEventRules.AllowsEventType(IsBranchDocument, type) &&
        (EditorCatalog.ExclusiveEventSlot(type) is not { } slot ||
         !Events(floor).Any(item => EditorCatalog.ExclusiveEventSlot(Type(item)) == slot));

    public bool PasteTileContents(int first, int last, TileClipboard clipboard, bool includeDecorations, bool overwrite,
        EditorCatalog? catalog = null)
    {
        if (first < 0 || first > last || last > LastFloor || clipboard.Angles.Length == 0)
            return false;
        bool repeat = first != last;
        if (repeat && !clipboard.IsSingle)
            return false;
        if (repeat) first = Math.Max(1, first);
        else last = Math.Min(LastFloor, first + clipboard.Angles.Length - 1);

        var actions = clipboard.Actions.ToLookup(Floor);
        var decorations = clipboard.Decorations.ToLookup(Floor);
        List<JObject> events = [];
        List<JObject> objects = [];
        HashSet<int> replaced = [];
        for (int floor = first; floor <= last; floor++)
        {
            int offset = repeat ? 0 : floor - first;
            if (!actions.Contains(offset) && !decorations.Contains(offset)) continue;
            int before = events.Count;
            CopyPastedEvents(floor, actions[offset], events, overwrite, catalog);
            if (overwrite && (!IsBranchDocument || events.Count != before)) replaced.Add(floor);
            if (includeDecorations && !IsBranchDocument)
                foreach (JObject item in decorations[offset])
                    objects.Add(CopyAtFloor(item, floor, null, LastFloor));
        }

        var removed = replaced.Count == 0 ? [] : _actions.Select((item, index) => (Item: item, Index: index))
            .Where(entry => TryReadFloor(entry.Item, out int floor) && replaced.Contains(floor) &&
                BranchEventRules.AllowsEventType(IsBranchDocument, entry.Item is JObject item ? Type(item) : "Twirl")).ToArray();
        ApplyPastedItems(events, objects, removed);
        return replaced.Count != 0 || events.Count != 0 || objects.Count != 0;
    }

    public void PasteEvents(int floor, IEnumerable<JObject> items, bool decoration)
    {
        if (decoration && IsBranchDocument)
            return;
        List<JObject> events = [];
        List<JObject> objects = [];
        if (decoration)
            foreach (JObject item in items)
                objects.Add(CopyAtFloor(item, floor, null, LastFloor));
        else
            CopyPastedEvents(floor, items, events, overwrite: false, catalog: null);
        ApplyPastedItems(events, objects, []);
    }

    private void CopyPastedEvents(int floor, IEnumerable<JObject> actions, List<JObject> events, bool overwrite,
        EditorCatalog? catalog)
    {
        HashSet<string>? occupied = null;
        foreach (JObject item in actions)
        {
            string type = Type(item);
            if (!BranchEventRules.AllowsEventOnFloor(IsBranchDocument, floor,
                    catalog?.Find(type)?.AllowFirstFloor != false, type)) continue;
            if (EditorCatalog.ExclusiveEventSlot(type) is { } slot)
            {
                occupied ??= overwrite ? new(StringComparer.Ordinal) : Events(floor)
                    .Select(item => EditorCatalog.ExclusiveEventSlot(Type(item))).OfType<string>().ToHashSet(StringComparer.Ordinal);
                if (!occupied.Add(slot)) continue;
            }
            events.Add(CopyAtFloor(item, floor, null, LastFloor));
        }
    }

    private void ApplyPastedItems(List<JObject> events, List<JObject> decorations, (JToken Item, int Index)[] removed)
    {
        bool actionsChanged = events.Count != 0 || removed.Length != 0;
        if (!actionsChanged && decorations.Count == 0)
            return;
        Apply(new(
            () =>
            {
                foreach (var (item, _) in removed) CurrentAction(item).Remove();
                foreach (var item in events) _actions.Add(item);
                foreach (var item in decorations) _decorations.Add(item);
            },
            () =>
            {
                foreach (var item in events) item.Remove();
                foreach (var item in decorations) item.Remove();
                foreach (var (item, index) in removed) _actions.Insert(index, CurrentAction(item));
            }, actionsChanged, DecorationList: decorations.Count != 0));
    }

    public bool Add(JObject value, bool decoration)
    {
        if (decoration ? IsBranchDocument : !CanAddEvent(Floor(value), Type(value)))
            return false;
        if (value.Parent is not null)
            value = (JObject)value.DeepClone();
        JArray list = decoration ? _decorations : _actions;
        var append = new LevelRenderer.EditorEventAppend(list.Count, decoration, (JObject)value.DeepClone());
        Apply(new(
            () =>
            {
                if (decoration) list.Add(value);
                else AddAction(value);
                if (_floorNumbers is { } numbers) IndexFloorNumber(numbers, value, Floor(value));
                _tileReferences?.AddRange(ReadTileReferences([value]));
            },
            () =>
            {
                if (decoration) value.Remove();
                else RemoveAction(value);
                if (_floorNumbers is { } numbers && value["floor"] is JValue number &&
                    numbers.TryGetValue(Floor(value), out var group))
                {
                    int index = group.FindLastIndex(candidate => ReferenceEquals(candidate, number));
                    if (index >= 0) group.RemoveAt(index);
                    if (group.Count == 0) numbers.Remove(Floor(value));
                }
                _tileReferences?.Remove(value);
            },
            false, EventAppend: append, DecorationList: decoration));
        return true;
    }

    public void Remove(JObject value)
    {
        if (value.Parent is not JArray list)
            return;
        int index = list.IndexOf(value);
        Apply(new(value.Remove, () => list.Insert(index, value), list == _actions, DecorationList: list == _decorations));
    }

    public void MoveDecoration(JObject value, JObject target)
    {
        int from = _decorations.IndexOf(value);
        int to = _decorations.IndexOf(target);
        if (from < 0 || to < 0 || from == to)
            return;
        Apply(new(
            () => { value.Remove(); _decorations.Insert(to, value); },
            () => { value.Remove(); _decorations.Insert(from, value); }, false, DecorationList: true));
    }

    public void RemoveDecorations(IEnumerable<JObject> selection)
        => RemoveItems(selection, decoration: true);

    public void RemoveItems(IEnumerable<JObject> selection, bool decoration)
    {
        JArray list = decoration ? _decorations : _actions;
        var entries = selection.Where(item => ReferenceEquals(item.Parent, list))
            .Select(item => (Item: item, Index: list.IndexOf(item))).OrderBy(entry => entry.Index).ToArray();
        if (entries.Length == 0)
            return;
        Apply(new(
            () => { foreach (var (item, _) in entries) item.Remove(); },
            () => { foreach (var (item, index) in entries) list.Insert(index, item); },
            !decoration, DecorationList: decoration));
    }

    public void CutTileContents(int floor, IEnumerable<JObject> actions, bool includeDecorations)
    {
        var events = actions.Select(item => (Item: item, Index: _actions.IndexOf(item))).Where(entry => entry.Index >= 0)
            .OrderBy(entry => entry.Index).ToArray();
        var decorations = includeDecorations ? _decorations.Select((item, index) => (Item: item, Index: index))
            .Where(entry => entry.Item is JObject item && Floor(item) == floor && IsTileDecoration(item)).ToArray() : [];
        if (events.Length == 0 && decorations.Length == 0) return;
        Apply(new(
            () =>
            {
                foreach (var (item, _) in events) item.Remove();
                foreach (var (item, _) in decorations) item.Remove();
            },
            () =>
            {
                foreach (var (item, index) in events) _actions.Insert(index, item);
                foreach (var (item, index) in decorations) _decorations.Insert(index, item);
            }, events.Length != 0, DecorationList: decorations.Length != 0));
    }

    public void PasteDecorations(IEnumerable<JObject> selection)
    {
        if (IsBranchDocument) return;
        JObject[] copies = selection.Select(item => (JObject)item.DeepClone()).ToArray();
        if (copies.Length != 0)
            Apply(new(
                () => { foreach (var item in copies) _decorations.Add(item); },
                () => { foreach (var item in copies) item.Remove(); }, false, DecorationList: true));
    }

    public void PasteDecorationsOnTiles(JObject[] selection, int first, int last)
    {
        if (IsBranchDocument) return;
        List<JObject> copies = [];
        for (int floor = first; floor <= last; floor++)
            foreach (JObject item in selection)
            {
                JObject copy = CopyAtFloor(item, floor, null, LastFloor);
                copy["relativeTo"] = "Tile";
                copies.Add(copy);
            }
        ApplyPastedItems([], copies, []);
    }

    public void SetDecorationLocks(IEnumerable<JObject> selection, bool locked)
    {
        var items = selection.Select(item => (Item: item, Previous: item["locked"]?.DeepClone())).ToArray();
        if (items.Length == 0)
            return;
        Apply(new(
            () => { foreach (var (item, _) in items) Write(item, locked ? new JValue(true) : null); },
            () => { foreach (var (item, previous) in items) Write(item, previous); }, false));

        static void Write(JObject item, JToken? token)
        {
            if (token is null) item.Remove("locked");
            else item["locked"] = token.DeepClone();
        }
    }

    public void Undo()
    {
        if (!CanUndo)
            return;
        Edit edit = _edits[--_revision];
        edit.Undo();
        Refresh(edit, undo: true);
    }

    public void Redo()
    {
        if (!CanRedo)
            return;
        Edit edit = _edits[_revision++];
        edit.Redo();
        Refresh(edit);
    }

    public void Save(string path, bool overwrite = true)
    {
        string destination = System.IO.Path.GetFullPath(path);
        string sourceDirectory = System.IO.Path.GetDirectoryName(PlaybackPath)!;
        string destinationDirectory = System.IO.Path.GetDirectoryName(destination)!;
        JObject root = BuildRootForWrite();
        if (string.Equals(sourceDirectory, destinationDirectory, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            EditorFileStorage.WriteChart(destination, root, overwrite);
        else
            EditorFileStorage.SaveChartWithAssets(destination, root, sourceDirectory, overwrite);
        Path = destination;
        _savedRevision = _revision;
    }

    internal IEnumerable<(string Text, bool Last)> BackupChunks(BranchDraft? draft = null)
    {
        const int ChunkSize = 32 * 1024;
        JObject backupRoot = BuildRootForBackup(draft);
        using var text = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var json = new JsonTextWriter(text);
        var buffer = text.GetStringBuilder();
        json.WriteStartObject();
        foreach (var property in backupRoot.Properties())
        {
            json.WritePropertyName(property.Name);
            if (property.Value is JArray items)
            {
                json.WriteStartArray();
                foreach (JToken item in items)
                {
                    item.WriteTo(json);
                    if (buffer.Length >= ChunkSize) yield return (TakeChunk(), false);
                }
                json.WriteEndArray();
            }
            else property.Value.WriteTo(json);
            if (buffer.Length >= ChunkSize) yield return (TakeChunk(), false);
        }
        json.WriteEndObject();
        yield return (TakeChunk(), true);

        string TakeChunk()
        {
            string result = buffer.ToString();
            buffer.Clear();
            return result;
        }
    }

    internal bool HasChangesToBackUp()
    {
        if (!Modified) return false;
        if (_savedRevision < 0) return true;
        var values = new Dictionary<(JObject Target, string Name), (JToken? Before, JToken? After)>();
        for (int i = Math.Min(_revision, _savedRevision); i < Math.Max(_revision, _savedRevision); i++)
        {
            if (_edits[i].Value is not { } change) return true;
            var key = (change.Target, change.Name);
            values[key] = values.TryGetValue(key, out var existing)
                ? (existing.Before, change.After) : (change.Before, change.After);
        }
        return values.Values.Any(value => !JToken.DeepEquals(value.Before, value.After));
    }

    public string PlaybackPath => Path ?? System.IO.Path.Combine(OperatingSystem.IsAndroid()
        ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : Environment.CurrentDirectory, "untitled.adofai");
    private const int CompactPlaybackActionCount = 250_000;

    public Level SnapshotForPlayback() => _actions.Count >= CompactPlaybackActionCount
        ? _level.CreateSnapshot(PlaybackPath, CopyPlaybackAction) : _level.CreateSnapshot(PlaybackPath);

    public Level SnapshotForOutput(BranchDraft? draft = null) => _branchWorkspace is null
        ? SnapshotForPlayback()
        : ToLevel(BuildRootForWrite(draft));

    private static JToken CopyPlaybackAction(JToken item) => TwirlEventToken.Pack(item) ?? item.DeepClone();

    public bool HasOnlyEffectChangesSince(int version) => version >= _lastFullPlaybackChange;
    public bool CanReusePlaybackChart(int version) => version >= _lastChartChange;

    public bool HasOnlyTileEditsSince(int version) =>
        version >= _lastNonTileEditChange && version < _lastChartChange;

    public bool HasOnlyEventAppendsSince(int version) =>
        version >= _lastNonAppendChange && version < _lastChartChange;

    public LevelRenderer.EditorChartPatch? PlaybackPatchSince(int version)
    {
        if (version < _lastUnpatchableChange || CanReusePlaybackChart(version)) return null;
        var patches = _playbackPatches.Where(patch => patch.Version > version).ToArray();
        if (patches.Length == 0) return null;
        bool tileEdits = Array.TrueForAll(patches, patch => patch.Insertion is not null || patch.TailRemoval != 0);
        bool preservesBindings = tileEdits && Array.TrueForAll(patches, patch => patch.Insertion is not { MovesEvents: true });
        var appends = Array.TrueForAll(patches, patch => patch.EventAppend.HasValue)
            ? Array.ConvertAll(patches, patch => patch.EventAppend!.Value) : null;
        return new(ApplyPatch, tileEdits, preservesBindings, appends);

        void ApplyPatch(JObject root)
        {
            for (int index = 0; index < patches.Length; index++)
            {
                var patch = patches[index];
                if (patch.TailRemoval != 0)
                {
                    RemoveTailAngles((JArray)root["angleData"]!, patch.TailRemoval);
                    continue;
                }
                if (patch.Insertion is not { } insert)
                {
                    var append = patch.EventAppend!.Value;
                    var target = (JArray)root[append.Decoration ? "decorations" : "actions"]!;
                    target.Add(!append.Decoration && target.Count >= CompactPlaybackActionCount
                        ? CopyPlaybackAction(append.Value) : append.Value.DeepClone());
                    continue;
                }
                // Sequential inputs extend the same run of tiles. Relocate the chart once for that run.
                var angles = new List<double>(insert.Angles);
                bool movesEvents = insert.MovesEvents;
                while (index + 1 < patches.Length && patches[index + 1].Insertion is { } next &&
                       next.Floor == insert.Floor + angles.Count)
                {
                    angles.AddRange(next.Angles);
                    movesEvents |= next.MovesEvents;
                    index++;
                }
                ApplyTileInsertion(root, insert.Floor, angles, movesEvents);
            }
        }
    }

    private static void ApplyTileInsertion(JObject root, int floor, List<double> angles, bool movesEvents)
    {
        var path = (JArray)root["angleData"]!;
        if (movesEvents)
        {
            var actions = (JArray)root["actions"]!;
            var decorations = (JArray)root["decorations"]!;
            var references = ReadTileReferences(actions.OfType<JObject>().Concat(decorations.OfType<JObject>()));
            WriteReferences(ReferenceChanges(references, path.Count, path.Count + angles.Count,
                target => target > floor ? target + angles.Count : target), true);
            MoveAnchors(AnchorsAfter(actions, floor), angles.Count);
            MoveAnchors(AnchorsAfter(decorations, floor), angles.Count);
            if (root["sharpFaiMods"] is JObject extension && extension["events"] is JArray modEvents)
                MoveAnchors(modEvents.OfType<JObject>().Select(item => item["anchor"]).OfType<JObject>()
                    .Where(item => Floor(item) > floor).Select(item => (Item: (JToken)item, Floor: Floor(item))), angles.Count);
            BranchAnchorRemapper.Insert(root, floor, angles.Count);
        }
        InsertAngles(path, floor, angles.Select(angle => new JValue(angle)));
    }

    private static void InsertAngles(JArray path, int floor, IEnumerable<JValue> angles)
    {
        if (floor == path.Count)
        {
            foreach (var angle in angles) path.Add(angle);
        }
        else
        {
            foreach (var angle in angles) path.Insert(floor++, angle);
        }
    }

    private static void RemoveTailAngles(JArray path, int count)
    {
        for (int end = path.Count - count; path.Count > end;)
            path.RemoveAt(path.Count - 1);
    }

    public LevelRenderer.EditorEffectPatch[] EffectChangesSince(int version)
    {
        if (version < _lastFullPlaybackChange)
            return [];
        return _effectChanges.Where(change => change.Value > version).Select(change =>
        {
            bool decoration = ReferenceEquals(change.Key.Parent, _decorations);
            return new LevelRenderer.EditorEffectPatch((decoration ? _decorations : _actions).IndexOf(change.Key),
                decoration, (JObject)change.Key.DeepClone());
        }).ToArray();
    }

    public void ForgetEffectChangesThrough(int version)
    {
        _playbackPatches.RemoveAll(patch => patch.Version <= version);
        if (version == PlaybackVersion)
            _effectChanges.Clear();
        else
            foreach (var item in _effectChanges.Where(change => change.Value <= version).Select(change => change.Key).ToArray())
                _effectChanges.Remove(item);
    }

    public string ImportDecorationImage(string sourcePath) => ImportAsset(sourcePath);

    public string ImportAsset(string sourcePath)
    {
        string folder = System.IO.Path.GetDirectoryName(PlaybackPath)!;
        string relative = System.IO.Path.GetRelativePath(folder, sourcePath);
        if (IsLocalAsset(relative))
            return relative;

        string name = System.IO.Path.GetFileNameWithoutExtension(sourcePath);
        string extension = System.IO.Path.GetExtension(sourcePath);
        for (int suffix = 1; ; suffix++)
        {
            string filename = (suffix == 1 ? name : $"{name}-{suffix}") + extension;
            string destination = System.IO.Path.Combine(folder, filename);
            try
            {
                File.Copy(sourcePath, destination, overwrite: false);
                return filename;
            }
            catch (IOException) when (File.Exists(destination))
            {
                // An existing asset may be used by another event. Choose a fresh name.
            }
        }
    }

    public static bool IsLocalAsset(string relative) => !System.IO.Path.IsPathRooted(relative) &&
        relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal) &&
        !relative.StartsWith("..\\", StringComparison.Ordinal);

    private JArray EnsureArray(string name)
    {
        if (_level.root[name] is JArray array)
            return array;
        array = [];
        _level.root[name] = array;
        return array;
    }

    public void CancelEditGroup(object group)
    {
        if (_revision == _edits.Count && _revision > 0 && ReferenceEquals(_edits[_revision - 1].Group, group) &&
            _savedRevision != _revision)
        {
            Undo();
            _edits.RemoveAt(_revision);
        }
    }

    private void Apply(Edit edit)
    {
        edit.Redo();
        if (edit.Group is not null && _revision == _edits.Count && _revision > 0 &&
            _savedRevision != _revision && ReferenceEquals(_edits[_revision - 1].Group, edit.Group))
        {
            var previous = _edits[_revision - 1];
            _edits[_revision - 1] = edit with { Undo = previous.Undo, Events = previous.Events || edit.Events,
                SettingsOnly = previous.SettingsOnly && edit.SettingsOnly,
                Value = previous.Value is { } first && edit.Value is { } last &&
                    ReferenceEquals(first.Target, last.Target) && first.Name == last.Name
                    ? last with { Before = first.Before } : null };
            Refresh(edit);
            return;
        }
        if (_revision < _edits.Count)
        {
            _edits.RemoveRange(_revision, _edits.Count - _revision);
            if (_savedRevision > _revision)
                _savedRevision = -1;
        }
        _edits.Add(edit);
        _revision++;
        Refresh(edit);
    }

    private void Refresh(Edit edit, bool undo = false)
    {
        ChangeVersion++;
        if (edit.DecorationList) DecorationListVersion++;
        if (edit.EditorOnly) return;
        PlaybackVersion = ChangeVersion;
        if (!edit.SettingsOnly)
        {
            _lastChartChange = ChangeVersion;
            if (undo || edit.Insertion is null && edit.TailRemoval == 0)
                _lastNonTileEditChange = ChangeVersion;
            if (undo || edit.EventAppend is null)
                _lastNonAppendChange = ChangeVersion;
            if (!undo && (edit.EventAppend is not null || edit.Insertion is not null || edit.TailRemoval != 0))
                _playbackPatches.Add(new(ChangeVersion, edit.Insertion, edit.EventAppend, edit.TailRemoval));
            else
            {
                _lastUnpatchableChange = ChangeVersion;
                _playbackPatches.Clear();
            }
        }
        if (edit.Effect is { } effect)
            _effectChanges[effect] = ChangeVersion;
        else
        {
            _lastFullPlaybackChange = ChangeVersion;
            _effectChanges.Clear();
        }
        if (edit.Events)
            IndexEvents();
        if (edit.Value is null && edit.EventAppend is null && edit.Insertion is null && edit.TailRemoval == 0)
        {
            _tileReferences = null;
            _floorNumbers = null;
        }
        else if (edit.Value?.Name == "floor")
            _floorNumbers = null;
    }

    private readonly record struct TileReference(JObject Owner, string Key, int Before, int After);

    private TileReference[] ReferenceChanges(int oldLast, int newLast, Func<int, int> relocate, int? insertionFloor = null) =>
        ReferenceChanges((_tileReferences ??= IndexTileReferences()).Candidates(insertionFloor), oldLast, newLast, relocate);

    private TileReferenceIndex IndexTileReferences()
    {
        var index = new TileReferenceIndex();
        index.AddRange(ReadTileReferences(_actions.OfType<JObject>().Concat(_decorations.OfType<JObject>())));
        return index;
    }

    private sealed class TileReferenceIndex
    {
        private readonly List<(JObject Owner, string Key)> _start = [];
        private readonly List<(JObject Owner, string Key)> _end = [];
        // A conservative bound stays valid if an edit is undone or a reference is removed.
        private int _maxStart = int.MinValue;

        public IEnumerable<(JObject Owner, string Key)> Candidates(int? floor) =>
            floor >= _maxStart ? _end : _end.Concat(_start);

        public void AddRange(IEnumerable<(JObject Owner, string Key)> references)
        {
            foreach (var (owner, key) in references)
            {
                var value = (JArray)owner[key]!;
                if (value[1]!.Value<string>() == "End")
                    _end.Add((owner, key));
                else
                {
                    _start.Add((owner, key));
                    int floor = (value[0] as JValue)?.Value switch
                    {
                        int number => number,
                        long number when number is >= int.MinValue and <= int.MaxValue => (int)number,
                        _ => int.MaxValue,
                    };
                    _maxStart = Math.Max(_maxStart, floor);
                }
            }
        }

        public void Remove(JObject owner)
        {
            _start.RemoveAll(reference => ReferenceEquals(reference.Owner, owner));
            _end.RemoveAll(reference => ReferenceEquals(reference.Owner, owner));
        }

        public void RecordReferenceMoves(TileReference[] moves)
        {
            foreach (var move in moves)
                if (move.After > _maxStart && ((JArray)move.Owner[move.Key]!)[1]!.Value<string>() == "Start")
                    _maxStart = move.After;
        }
    }

    private static IEnumerable<(JObject Owner, string Key)> ReadTileReferences(IEnumerable<JObject> actions)
    {
        foreach (JObject item in actions)
        {
            if (IsAbsoluteReference(item["startTile"])) yield return (item, "startTile");
            if (IsAbsoluteReference(item["endTile"])) yield return (item, "endTile");
            if (IsAbsoluteReference(item["relativeTo"]) && Type(item) == "PositionTrack") yield return (item, "relativeTo");
        }
    }

    private static string[] TileReferenceKeys(JObject item) => Type(item) == "PositionTrack"
        ? ["startTile", "endTile", "relativeTo"] : ["startTile", "endTile"];

    private static bool IsAbsoluteReference(JToken? token) =>
        token is JArray { Count: >= 2 } value && value[1] is JValue { Value: "Start" or "End" };

    private static TileReference[] ReferenceChanges(IEnumerable<(JObject Owner, string Key)> references,
        int oldLast, int newLast, Func<int, int> relocate)
    {
        var result = new List<TileReference>();
        foreach (var (owner, key) in references)
        {
            var value = (JArray)owner[key]!;
            int before = value[0]!.Value<int>();
            bool fromEnd = value[1]!.Value<string>() == "End";
            int after = relocate(before + (fromEnd ? oldLast : 0)) - (fromEnd ? newLast : 0);
            if (before != after) result.Add(new(owner, key, before, after));
        }
        return result.ToArray();
    }

    private static void WriteReferences(TileReference[] references, bool redo)
    {
        foreach (var item in references)
            ((JArray)item.Owner[item.Key]!)[0] = redo ? item.After : item.Before;
    }

    public void PositionTiles(int first, int last, double x, double y)
    {
        if (IsBranchDocument || first < 0 || last > LastFloor || first > last || !double.IsFinite(x) || !double.IsFinite(y) ||
            Math.Abs(x) + Math.Abs(y) < 1e-9) return;
        bool single = first == last;
        var changes = new List<(JObject Item, JObject? Before, JObject After)>();
        Add(first, x, y, single);
        if (!single && last < LastFloor) Add(last + 1, -x, -y, false);
        Apply(new(
            () =>
            {
                foreach (var change in changes)
                {
                    if (change.Before is null) _actions.Add(change.Item);
                    Replace(change.Item, change.After);
                }
            },
            () =>
            {
                foreach (var change in changes)
                    if (change.Before is null) change.Item.Remove();
                    else Replace(change.Item, change.Before);
            }, true));

        void Add(int floor, double dx, double dy, bool justThis)
        {
            JObject? existing = Events(floor).LastOrDefault(item => Type(item) == "PositionTrack" &&
                (item.Value<bool?>("justThisTile") ?? false) == justThis);
            JObject item = existing ?? new JObject { ["floor"] = floor, ["eventType"] = "PositionTrack" };
            JObject? before = existing is null ? null : (JObject)item.DeepClone();
            JObject after = (JObject)item.DeepClone();
            JArray? offset = after["disabled"] is JObject flags && flags.Value<bool?>("positionOffset") == true
                ? null : after["positionOffset"] as JArray;
            after["positionOffset"] = new JArray((offset?.ElementAtOrDefault(0)?.Value<double?>() ?? 0) + dx,
                (offset?.ElementAtOrDefault(1)?.Value<double?>() ?? 0) + dy);
            after["justThisTile"] = justThis;
            if (after["disabled"] is JObject disabled) disabled["positionOffset"] = false;
            changes.Add((item, before, after));
        }

        static void Replace(JObject target, JObject value)
        {
            target.RemoveAll();
            foreach (JProperty property in value.Properties()) target.Add(property.Name, property.Value.DeepClone());
        }
    }

    public bool IsMidspinAt(int floor) => floor >= 0 && floor < LastFloor && _angles[floor]!.Value<double>() == 999;

    internal double? FullSpinAngle(int floor)
    {
        if (floor <= 0 || floor > LastFloor) return null;
        double angle = _angles[floor - 1]!.Value<double>();
        return angle == 999 ? angle : ((angle + 180) % 360 + 360) % 360;
    }

    public bool IsTileBacktrack(int floor, double angle)
        => angle != 999 && TileBacktrackAngle(floor) is { } backwards && SameDirection(angle, backwards);

    public double? TileBacktrackAngle(int floor)
    {
        if (floor < 0 || floor > LastFloor || IsMidspinAt(floor))
            return null;
        double backwards = IncomingAngle(floor) + 180;
        return floor == LastFloor || !SameDirection(_angles[floor]!.Value<double>(), backwards) ? backwards : null;
    }

    internal static bool SameDirection(double first, double second) => Math.Abs(Math.IEEERemainder(first - second, 360)) < .0001;

    private (JToken Item, int Floor)[] AnchorsAfter(int floor) =>
        AnchorsAfter(_actions, floor).Concat(AnchorsAfter(_decorations, floor))
            .Concat(ModEvents?.OfType<JObject>().Select(item => item["anchor"]).OfType<JObject>()
                .Where(item => Floor(item) > floor).Select(item => (Item: (JToken)item, Floor: Floor(item))) ?? []).ToArray();

    private static IEnumerable<(JToken Item, int Floor)> AnchorsAfter(JArray items, int floor)
    {
        foreach (JToken item in items)
            if (TryReadFloor(item, out int anchor) && anchor > floor)
                yield return (item, anchor);
    }

    private static void MoveAnchors(IEnumerable<(JToken Item, int Floor)> anchors, int offset)
    {
        foreach (var (anchor, floor) in anchors)
        {
            JToken item = CurrentAction(anchor);
            if (item is JRaw packed)
                TwirlEventToken.Move(packed, floor + offset);
            else if (item["floor"] is JValue { Type: JTokenType.Integer } number)
                number.Value = floor + offset;
            else
                item["floor"] = floor + offset;
        }
    }

    private static JToken CurrentAction(JToken item) =>
        item is JRaw ? item.Annotation<JObject>() ?? item : item;

    private FloorAnchorIndex IndexFloorNumbers()
    {
        var numbers = new FloorAnchorIndex();
        foreach (var (floor, items) in _eventsByFloor)
        {
            if (items is JToken single)
                IndexFloorNumber(numbers, single, floor);
            else
                foreach (var item in (List<JToken>)items)
                    IndexFloorNumber(numbers, item, floor);
        }
        foreach (var item in _decorations.OfType<JObject>())
            IndexFloorNumber(numbers, item, Floor(item));
        if (ModEvents is { } modEvents)
            foreach (var item in modEvents.OfType<JObject>())
                if (item["anchor"] is JObject anchor && TryReadFloor(anchor, out int floor))
                    IndexFloorNumber(numbers, anchor, floor);
        return numbers;
    }

    private static void IndexFloorNumber(FloorAnchorIndex index, JToken item, int floor)
    {
        if ((item is JRaw packed ? packed : item["floor"]) is not JValue number)
            return;
        if (!index.TryGetValue(floor, out var group))
            index.Add(floor, group = []);
        group.Add(number);
    }

    private void ShiftFloorAnchors(int[] floors, int offset)
    {
        if (floors.Length == 0) return;
        var index = _floorNumbers ??= IndexFloorNumbers();
        // Move from the far end so a destination never overwrites a bucket still to be moved.
        int indexInFloors = offset > 0 ? floors.Length - 1 : 0;
        int step = offset > 0 ? -1 : 1;
        for (; (uint)indexInFloors < (uint)floors.Length; indexInFloors += step)
        {
            int previous = floors[indexInFloors];
            int floor = previous + offset;
            index.TryGetValue(previous, out var numbers);
            index.Remove(previous);
            index.Add(floor, numbers!);
            object value = floor;
            foreach (var number in numbers!)
                if (number is JRaw packed) TwirlEventToken.Move(packed, floor);
                else number.Value = value;
            if (_eventsByFloor.Remove(previous, out var events)) _eventsByFloor.Add(floor, events);
        }
    }

    private sealed class FloorAnchorIndex
    {
        private readonly Dictionary<int, List<JValue>> _numbers = [];
        private readonly SortedSet<int> _floors = [];

        public bool TryGetValue(int floor, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<JValue>? group) =>
            _numbers.TryGetValue(floor, out group);

        public void Add(int floor, List<JValue> group)
        {
            _numbers.Add(floor, group);
            _floors.Add(floor);
        }

        public void Remove(int floor)
        {
            _numbers.Remove(floor);
            _floors.Remove(floor);
        }

        public bool HasAfter(int floor) => _floors.Count != 0 && _floors.Max > floor;

        public int[] After(int floor) => HasAfter(floor) ? _floors.GetViewBetween(floor + 1, int.MaxValue).ToArray() : [];
    }

    private void AddAction(JObject item)
    {
        _actions.Add(item);
        IndexAction(item, Floor(item));
    }

    private void RemoveAction(JObject item)
    {
        item.Remove();
        int floor = Floor(item);
        if (_eventsByFloor[floor] is List<JToken> events)
        {
            events.Remove(item);
            if (events.Count == 1) _eventsByFloor[floor] = events[0];
        }
        else
            _eventsByFloor.Remove(floor);
    }

    private void IndexAction(JToken item, int floor)
    {
        if (!_eventsByFloor.TryGetValue(floor, out var events))
            _eventsByFloor.Add(floor, item);
        else if (events is List<JToken> list)
            list.Add(item);
        else
            _eventsByFloor[floor] = new List<JToken> { (JToken)events, item };
    }

    private void IndexEvents()
    {
        _eventsByFloor.Clear();
        foreach (JToken item in _actions)
            if (TryReadFloor(item, out int floor))
                IndexAction(item, floor);
    }

}
