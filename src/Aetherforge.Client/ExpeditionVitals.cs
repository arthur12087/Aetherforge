using Aetherforge.Domain;
using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// Read-only screen-space HUD. Stage refreshes after posing actors and tracking the camera.
/// Native font sizes never inherit camera zoom; drawing uses fixed storage and no child nodes.
/// </summary>
public partial class ExpeditionVitals : Control
{
    private const int ActorLimit = 5, NumberLimit = 10;
    private const int LegacyNumberCandidates = 20;
    private const int SpatialStationaryCandidate = LegacyNumberCandidates + 4;
    private const double NumberLife = .65;
    /// <summary>Blows on the same target this close together add up into one growing number.</summary>
    internal const double MergeWindow = .20;
    /// <summary>Heavy and lethal/boss numbers are drawn larger; they step down if the bar has no room.</summary>
    internal static readonly float[] TierScale = { 1.5f, 1.25f, 1f };
    private ExpeditionSimulation _simulation = null!;
    private Camera3D _camera = null!;
    private SubViewport _viewport = null!;
    private Control _stage = null!;
    private PresentationBatch? _spatial;
    private double PresentationElapsed => _spatial == null ? _simulation.Elapsed : _spatial.VisualUs / 1e6;

    internal void RefreshSpatial(PresentationBatch batch)
    {
        _spatial = batch;
        Refresh();
    }

    internal IEnumerable<(int Id, int Actor, ulong Identity, string Text, bool Visible, Rect2 Rect, string Placement, double At,
        IReadOnlyList<int> Ids, int Tier, int Size)> SpatialNumbers()
    {
        foreach (var number in _numbers)
            if (number.Active) yield return (number.EventId, number.Actor, number.Identity,
                number.Text, number.Visible, number.Rect, number.Placement, number.At, number.Ids, number.Tier, number.Size);
    }
    private IReadOnlyList<ExpeditionActor> _party = null!, _enemies = null!;
    private Font _body = null!, _strong = null!;
    private readonly Texture2D[] _roles = new Texture2D[3];
    private readonly ActorPlate[] _actors = new ActorPlate[ActorLimit];
    private readonly CombatNumber[] _numbers = new CombatNumber[NumberLimit];
    private readonly int[] _numberOrder = new int[NumberLimit];
    private readonly bool[] _numberWasSafe = new bool[NumberLimit], _numberWasPrimary = new bool[NumberLimit], _numberCovered = new bool[ActorLimit];
    private readonly Rect2[] _occupied = new Rect2[ActorLimit * 2 + NumberLimit + 1];
    private int _occupiedCount, _lastEvent, _enemyEventFloor, _hovered = -1, _boss = -1;
    private int _nameSize, _dataSize, _numberSize;
    private float _scale;
    private Transform2D _toLocal;
    private Rect2 _safe, _bossRect;
    public bool DetailedHud { get; set; }
    public int SelectedMemberIndex { get; set; }
    public int ActiveFeedbackCount { get; private set; }
    public int VisibleFeedbackCount { get; private set; }
    public int MaxFeedbackPerActor { get; private set; }
    public int VisibleVitalCount { get; private set; }
    public int VisibleAllyCount { get; private set; }
    public int VisibleNameCount { get; private set; }
    public bool VisibleDamage { get; private set; }
    public bool VisibleHealing { get; private set; }
    private readonly int[] _feedbackPerActor = new int[ActorLimit];
    private int _activeNumberTargets;

    private sealed class ActorPlate
    {
        internal ulong Identity;
        internal string Name = "", ShortName = "", Stats = "", ShownName = "";
        internal float Health = -1, MaxHealth = -1;
        internal bool Projected, Visible, Enemy, Boss, Inspected, Shielded, ShowStats;
        internal Vector2 Anchor, Foot;
        internal Rect2 Head, Hit, Rect, NameRect, MarchSilhouette;
        internal Vector2 NameMeasure, ShortMeasure, StatsMeasure;
    }

    private sealed class CombatNumber
    {
        internal bool Active, Heal, Visible, Lethal, Heavy;
        internal int Actor, EventId, Candidate = -1, CoveragePass;
        internal ulong Identity;
        /// <summary>At: first blow (travel); HitAt: latest merged blow (life, fade and pop).</summary>
        internal double At, HitAt;
        internal float Amount;
        /// <summary>0 normal, 1 heavy, 2 lethal or boss.</summary>
        internal int Tier, Step, Size;
        internal readonly List<int> Ids = new();
        internal string Text = "";
        internal Vector2 Measure;
        internal Rect2 Rect, Travel, Reservation;
        internal float Rise;
        internal string Placement = "";
    }

    public void Bind(ExpeditionSimulation simulation, Camera3D camera, SubViewport viewport,
        IReadOnlyList<ExpeditionActor> party, IReadOnlyList<ExpeditionActor> enemies)
    {
        _simulation = simulation; _camera = camera; _viewport = viewport; _party = party; _enemies = enemies;
        ResetFeedback();
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        ClipContents = true;
        _stage = (Control)_viewport.GetParent();
        _body = BrassUi.BodyFont; _strong = BrassUi.StrongFont;
        _scale = BrassUi.Scale;
        _nameSize = BrassUi.S(14); _dataSize = BrassUi.S(13); _numberSize = BrassUi.S(18);
        _roles[0] = BrassUi.Icon("shield"); _roles[1] = BrassUi.Icon("rifle"); _roles[2] = BrassUi.Icon("heal");
        for (int i = 0; i < ActorLimit; i++) _actors[i] = new ActorPlate();
        for (int i = 0; i < NumberLimit; i++) _numbers[i] = new CombatNumber();
    }

    /// <summary>Also skips retained history when binding a running simulation or resetting.</summary>
    public void ResetFeedback()
    {
        foreach (var number in _numbers) if (number != null) number.Active = number.Visible = false;
        foreach (var plate in _actors) if (plate != null) plate.Identity = 0;
        _enemyEventFloor = 0;
        _lastEvent = _simulation == null || _simulation.Events.Count == 0 ? 0 : _simulation.Events[^1].Id;
    }

    internal void ResetEnemyFeedback(int eventFloor)
    {
        foreach (var number in _numbers) if (number != null && number.Actor >= 3) number.Active = number.Visible = false;
        _enemyEventFloor = eventFloor;
    }

    /// <summary>No Advance and no engine-delta clock: all transients are aged by real Elapsed.</summary>
    public void Refresh()
    {
        if (_body == null || _simulation == null || Size.X < 2 || Size.Y < 2) return;
        _safe = new Rect2(Vector2.One * U(6), Size - Vector2.One * U(12));
        _toLocal = GetGlobalTransformWithCanvas().AffineInverse() * _stage.GetGlobalTransformWithCanvas();
        _occupiedCount = 0; _hovered = -1; _boss = -1; _bossRect = default;
        for (int i = 0; i < ActorLimit; i++) SampleActor(i);
        if (_spatial == null) ConsumeEvents();
        else ConsumeSpatialEvents(_spatial);
        PlaceBoss();
        // Every health/role row gets a chance before a long optional name can occupy its space.
        int selected = Math.Clamp(SelectedMemberIndex, 0, 2);
        PlaceVital(selected);
        // Give the higher rear silhouette a row before a lower neighbour takes its only headroom.
        for (int i = ActorLimit - 1; i >= 0; i--) if (i != selected) PlaceVital(i);
        bool missingAlly = false;
        for (int i = 0; i < 3; i++) missingAlly |= _actors[i].Projected && _actors[i].Health > 0 && !_actors[i].Visible;
        if (missingAlly)
        {
            // A short shared rail is the compact fallback: do not drop essential ally HP
            // just because large text/nearby silhouettes consume overhead space.
            _occupiedCount = 0;
            if (_bossRect.HasArea()) Reserve(_bossRect);
            foreach (var actor in _actors) actor.Visible = false;
            PlacePartyRail();
            for (int i = 0; i < ActorLimit; i++) if (!_actors[i].Visible) PlaceVital(i);
        }
        // Inspection/selection have priority over optional names of neighbours.
        if (_hovered >= 0) PlacePlate(_hovered);
        if (selected != _hovered) PlacePlate(selected);
        // Identification is resolved before feedback, including optional neighbour names.
        for (int i = 0; i < ActorLimit; i++) if (i != selected && i != _hovered) PlacePlate(i);
        PlaceNumbers();
        ActiveFeedbackCount = VisibleFeedbackCount = MaxFeedbackPerActor = VisibleVitalCount = VisibleAllyCount = VisibleNameCount = 0;
        VisibleDamage = VisibleHealing = false; Array.Clear(_feedbackPerActor);
        foreach (var number in _numbers)
        {
            if (number.Active) { ActiveFeedbackCount++; MaxFeedbackPerActor = Math.Max(MaxFeedbackPerActor, ++_feedbackPerActor[number.Actor]); }
            if (number.Visible) { VisibleFeedbackCount++; VisibleHealing |= number.Heal; VisibleDamage |= !number.Heal; }
        }
        foreach (var actor in _actors) { if (actor.Visible) { VisibleVitalCount++; if (!actor.Enemy) VisibleAllyCount++; } if (actor.ShownName.Length > 0) VisibleNameCount++; }
        QueueRedraw();
    }

    private float U(float value) => value * _scale;
    private Vector2 Measure(string text, Font font, int size) => font.GetStringSize(text, HorizontalAlignment.Left, -1, size);
    private float Line(Font font, int size) => font.GetHeight(size);

    private Vector2 Project(Vector3 point)
    {
        var screen = _camera.UnprojectPosition(point);
        screen *= _stage.Size / new Vector2(Math.Max(2, _viewport.Size.X), Math.Max(2, _viewport.Size.Y));
        return _toLocal * screen;
    }

    private void SampleActor(int index)
    {
        var plate = _actors[index];
        bool wasVisible = plate.Visible;
        var previousNameRect = plate.NameRect;
        plate.Visible = plate.Projected = false;
        var previousIdentity = plate.Identity;
        plate.Identity = 0;
        plate.NameRect = plate.MarchSilhouette = default; plate.ShownName = ""; plate.ShowStats = false;
        plate.Enemy = index >= 3;
        int enemy = index - 3;
        if (index < 3 ? index >= _party.Count : enemy >= Math.Min(_enemies.Count, _spatial?.View.SpatialEnemies.Count ?? _simulation.Enemies.Count)) return;
        var actor = index < 3 ? _party[index] : _enemies[enemy];
        if (!GodotObject.IsInstanceValid(actor)) return;
        // Stage owns logical session/attempt/encounter/slot identity. Its actor survives
        // DTO clones and is retired on a real reset or composition change.
        plate.Identity = actor.GetInstanceId();
        var view = _spatial?.View;
        var member = view != null && index < 3 ? view.Members[index] : null;
        var hostile = view != null && index >= 3 ? view.SpatialEnemies[enemy] : null;
        string name = member?.Name ?? hostile?.Name ?? (index < 3 ? _simulation.Party[index].Name : _simulation.Enemies[enemy].Name);
        float hp = member?.Health ?? hostile?.Health ?? (index < 3 ? _simulation.Party[index].Health : _simulation.Enemies[enemy].Health);
        float max = member?.Stats.MaxHealth ?? hostile?.MaxHealth ?? (index < 3 ? _simulation.Party[index].MaxHealth : _simulation.Enemies[enemy].MaxHealth);
        bool shielded = index == 0 && (view?.ShieldRemaining ?? _simulation.ShieldRemaining) > 0 && hp > 0;
        var phase = view?.Phase ?? _simulation.Phase;
        if (previousIdentity != plate.Identity || plate.Name != name)
        {
            plate.Name = name;
            plate.ShortName = actor.Kind switch
            {
                "guard" => "Guarda", "gunner" => "Pistoleiro", "healer" => "Alquimista",
                "foreman" => "Capataz", "scavenger" => "Catador", "sentry" => "Sentinela",
                "watcher" => "Vigia", "drone" => "Drone", _ => "Rato"
            };
            plate.NameMeasure = Measure(name, _strong, _nameSize);
            plate.ShortMeasure = Measure(plate.ShortName, _strong, _nameSize);
            plate.Health = -1; wasVisible = false;
        }
        if (plate.Health != hp || plate.MaxHealth != max || plate.Shielded != shielded)
        {
            plate.Health = hp; plate.MaxHealth = max; plate.Shielded = shielded;
            plate.Stats = HealthText(hp, max) + (shielded ? " · Protegido" : "");
            plate.StatsMeasure = Measure(plate.Stats, _body, _dataSize);
        }
        plate.Boss = actor.Kind == "foreman";
        if (plate.Boss && hp > 0 && phase == ExpeditionPhase.Combat) _boss = index;
        // Hide enemies while marching toward them; the real actors remain untouched.
        if (plate.Enemy && phase == ExpeditionPhase.March) return;
        var point = (_spatial != null ? actor.HeadPoint : actor.GlobalPosition + Vector3.Up * actor.Height) + Vector3.Up * .20f;
        if (_camera.IsPositionBehind(point)) return;
        plate.Anchor = Project(point);
        plate.Foot = Project(actor.GlobalPosition);
        float radius = actor.Kind is "rat" or "drone" ? .85f : .48f;
        float half = Math.Max(U(14), Math.Abs(Project(point + Vector3.Right * radius).X - plate.Anchor.X));
        // Protect the face/rotor as well as the anchor; labels/numbers may never cross this region.
        float lowerHead = Project(actor.GlobalPosition + Vector3.Up * (actor.Height - (actor.Kind == "drone" ? 1.3f : .75f))).Y;
        plate.Head = new Rect2(plate.Anchor + new Vector2(-half, -U(2)), new Vector2(half * 2, Math.Max(U(24), lowerHead - plate.Anchor.Y + U(4))));
        plate.Hit = new Rect2(plate.Anchor + new Vector2(-half - U(4), -U(24)), new Vector2(half * 2 + U(8),
            Math.Max(U(48), Project(actor.GlobalPosition).Y - plate.Anchor.Y + U(24))));
        plate.Projected = _safe.Intersects(plate.Head);
        if (!plate.Projected) return;
        if (_spatial != null && phase == ExpeditionPhase.March && hp > 0 &&
            actor.SpatialFraming is { } framing)
        {
            // Both LODs share the reviewed envelope, so the name layout does not change at a LOD switch.
            var silhouette = new Rect2(Project(framing.Transform * framing.Bounds.GetEndpoint(0)), Vector2.Zero);
            for (int corner = 1; corner < 8; corner++)
                silhouette = silhouette.Expand(Project(framing.Transform * framing.Bounds.GetEndpoint(corner)));
            plate.MarchSilhouette = silhouette;
        }
        var mouse = GetLocalMousePosition();
        if (hp > 0 && _safe.HasPoint(mouse) && (plate.Hit.HasPoint(mouse) ||
            (wasVisible && (plate.Rect.HasPoint(mouse) || previousNameRect.HasPoint(mouse))))) _hovered = index;
        plate.Inspected = index == Math.Clamp(SelectedMemberIndex, 0, 2);
    }

    private static string HealthText(float hp, float max) =>
        Math.Ceiling(hp).ToString("0", CultureInfo.InvariantCulture) + " / " + Math.Ceiling(max).ToString("0", CultureInfo.InvariantCulture);

    private void ConsumeEvents()
    {
        bool terminal = _simulation.Phase is ExpeditionPhase.Complete or ExpeditionPhase.Defeat or ExpeditionPhase.Retreated;
        foreach (var number in _numbers)
        {
            number.Visible = false;
            if (number.Active && (terminal || _simulation.Elapsed - number.At >= NumberLife ||
                number.Identity != _actors[number.Actor].Identity)) number.Active = false;
        }
        foreach (var e in _simulation.Events)
        {
            if (e.Id <= _lastEvent) continue;
            _lastEvent = e.Id;
            if (terminal || e.Kind is not ("hurt" or "heal") || e.Amount <= 0 || !float.IsFinite(e.Amount) ||
                e.Target < 0 || e.Target >= ActorLimit || e.At > _simulation.Elapsed || _simulation.Elapsed - e.At >= NumberLife) continue;
            // Old-encounter enemy feedback must not attach to a newly spawned actor with the same index.
            if (e.Target >= 3 && (_simulation.Phase == ExpeditionPhase.March || e.Id <= _enemyEventFloor || _actors[e.Target].Identity == 0)) continue;
            AddNumber(e);
        }
    }

    private void ConsumeSpatialEvents(PresentationBatch batch)
    {
        foreach (var number in _numbers)
        {
            number.Visible = false;
            if (number.Active && (PresentationElapsed - number.HitAt >= NumberLife ||
                number.Identity != _actors[number.Actor].Identity)) number.Active = false;
        }
        foreach (var e in batch.Feedback)
        {
            bool heal = e.Kind == "heal" || e.Spatial?.Action?.Profile == ExpeditionActionProfile.Infusion;
            if (e.Kind is not ("ActionResolved" or "heal") || e.Target < 0 || e.Target >= ActorLimit ||
                _actors[e.Target].Identity == 0 || e.Target >= 3 && batch.View.Phase == ExpeditionPhase.March) continue;
            float amount = e.Spatial?.EffectiveAmount ?? e.Amount;
            if (amount > 0 && float.IsFinite(amount))
                AddImpactNumber(e.Target, e.Id, CombatPresentationCoordinator.EventUs(e) / 1e6, amount, heal,
                    e.Spatial?.IsLethal == true, e.Spatial?.Action?.Profile == ExpeditionActionProfile.ForemanHeavy);
        }
    }

    private void AddNumber(ExpeditionEvent e) => AddImpactNumber(e.Target, e.Id, e.At, e.Amount, e.Kind == "heal");

    private void AddImpactNumber(int target, int eventId, double at, float amount, bool heal,
        bool lethal = false, bool heavy = false)
    {
        // Re-sampling the same batch never counts a blow twice.
        foreach (var number in _numbers) if (number.Active && number.Ids.Contains(eventId)) return;
        if (_spatial != null && !heal)
        {
            // Phase 4: blows on the same target inside 200 ms add up into one number that grows.
            foreach (var number in _numbers)
            {
                if (!number.Active || number.Heal || number.Actor != target || number.Identity != _actors[target].Identity ||
                    at < number.HitAt || at - number.HitAt > MergeWindow) continue;
                number.Amount += amount; number.HitAt = at; number.EventId = eventId; number.Ids.Add(eventId);
                number.Lethal |= lethal; number.Heavy |= heavy;
                number.Text = "−" + Math.Ceiling(number.Amount).ToString("0", CultureInfo.InvariantCulture);
                Classify(number);
                return;
            }
        }
        int count = 0;
        CombatNumber? free = null, oldest = null, sameActor = null, sameKind = null;
        foreach (var number in _numbers)
        {
            if (!number.Active) { free ??= number; continue; }
            if (oldest == null || number.At < oldest.At) oldest = number;
            if (number.Actor != target) continue;
            count++;
            if (sameActor == null || number.At < sameActor.At) sameActor = number;
            if (number.Heal == heal && (sameKind == null || number.At < sameKind.At)) sameKind = number;
        }
        // Keep damage and healing separate; saturation replaces a same-kind item first.
        var slot = count >= 2 ? sameKind ?? sameActor! : free ?? oldest!;
        slot.Active = true; slot.Actor = target; slot.Identity = _actors[target].Identity;
        slot.Heal = heal; slot.At = slot.HitAt = at; slot.EventId = eventId;
        slot.Ids.Clear(); slot.Ids.Add(eventId);
        slot.Amount = amount; slot.Lethal = lethal; slot.Heavy = heavy; slot.Step = 0;
        slot.Candidate = -1; slot.CoveragePass = 0; slot.Placement = "pending";
        slot.Rect = slot.Travel = slot.Reservation = default; slot.Rise = 0;
        slot.Text = (heal ? "+" : "−") + Math.Ceiling(amount).ToString("0", CultureInfo.InvariantCulture);
        Classify(slot);
    }

    /// <summary>
    /// Three tiers with emphasis proportional to the real impact: normal; heavy (a quarter of the
    /// target's health, or the Foreman's slam); lethal or boss. Only the spatial expedition uses tiers.
    /// </summary>
    private void Classify(CombatNumber number)
    {
        var plate = _actors[number.Actor];
        number.Tier = _spatial == null || number.Heal ? 0
            : number.Lethal || plate.Boss ? 2
            : number.Heavy || number.Amount >= .25f * Math.Max(1, plate.MaxHealth) ? 1 : 0;
        Resize(number);
    }

    private void Resize(CombatNumber number)
    {
        float scale = number.Tier == 0 ? 1 : TierScale[Math.Min(number.Step, TierScale.Length - 1)];
        number.Size = Math.Max(1, (int)Math.Round(_numberSize * scale));
        number.Measure = Measure(number.Text, _strong, number.Size);
    }

    private bool Fits(Rect2 rect, bool avoidMarchSilhouettes = false)
    {
        if (!_safe.Encloses(rect)) return false;
        for (int i = 0; i < ActorLimit; i++)
        {
            var actor = _actors[i];
            if (ProtectsHead(actor) && rect.Intersects(actor.Head)) return false;
            if (avoidMarchSilhouettes && actor.MarchSilhouette.HasArea() && rect.Intersects(actor.MarchSilhouette))
                return false;
        }
        for (int i = 0; i < _occupiedCount; i++) if (rect.Intersects(_occupied[i])) return false;
        return true;
    }

    // A fallen actor still owns its feedback anchor. Its upright head rectangle no longer blocks the HUD.
    private bool ProtectsHead(ActorPlate plate) => plate.Projected && (_spatial == null || plate.Health > 0);

    private void Reserve(Rect2 rect) => _occupied[_occupiedCount++] = rect.Grow(U(3));

    private void PlaceBoss()
    {
        if (_boss < 0) return;
        var plate = _actors[_boss];
        float width = Math.Max(U(238), plate.NameMeasure.X + plate.StatsMeasure.X + U(28));
        float height = Line(_strong, _nameSize) + U(21);
        for (int side = 0; side < 3; side++)
        {
            float x = side == 0 ? _safe.End.X - width : side == 1 ? (Size.X - width) / 2 : _safe.Position.X;
            var rect = new Rect2(x, _safe.Position.Y, width, height);
            if (!Fits(rect)) continue;
            _bossRect = rect; Reserve(rect); break;
        }
    }

    private void PlaceVital(int index)
    {
        var plate = _actors[index];
        if (!plate.Projected || plate.Health <= 0 || plate.Boss) return;
        var size = new Vector2(U(plate.Enemy ? 56 : 76), U(18));
        int overheadRows = _spatial == null ? 3 : 2;
        for (int lift = 0; lift < overheadRows; lift++)
        {
            var rect = new Rect2(plate.Anchor.X - size.X / 2, plate.Anchor.Y - U(5) - size.Y - lift * U(22), size.X, size.Y);
            if (!Fits(_spatial == null ? rect : rect.Grow(U(3)))) continue;
            plate.Rect = rect; plate.Visible = true; Reserve(rect); return;
        }
        if (_spatial != null && TrySpatialSideChannel(index, size, plate.Anchor.Y - size.Y / 2, out var side))
        {
            plate.Rect = side; plate.Visible = true; Reserve(side);
        }
    }

    private void PlacePartyRail()
    {
        var size = new Vector2(U(76), U(18));
        float width = size.X * 3 + U(12);
        float center = (_actors[0].Anchor.X + _actors[1].Anchor.X + _actors[2].Anchor.X) / 3;
        float x = Math.Clamp(center - width / 2, _safe.Position.X, Math.Max(_safe.Position.X, _safe.End.X - width));
        var rail = new Rect2(x, _safe.End.Y - size.Y, width, size.Y);
        if (!Fits(rail)) rail.Position = new Vector2(_safe.Position.X, rail.Position.Y);
        if (!Fits(rail)) rail.Position = new Vector2(_safe.End.X - width, rail.Position.Y);
        if (!Fits(rail)) return;
        for (int slot = 0; slot < 3; slot++)
        {
            var actor = _actors[2 - slot];
            if (!actor.Projected) continue;
            actor.Rect = new Rect2(rail.Position + Vector2.Right * slot * (size.X + U(6)), size);
            actor.Visible = true; Reserve(actor.Rect);
        }
    }

    private void PlacePlate(int index)
    {
        var plate = _actors[index];
        if (!plate.Visible) return;
        bool inspected = plate.Inspected || index == _hovered;
        bool named = inspected || DetailedHud || plate.Enemy;
        if (!named) return;
        bool avoidMarchSilhouettes = _spatial?.View.Phase == ExpeditionPhase.March;
        // Drop secondary text before dropping identification; never shrink native glyphs.
        for (int detail = 0; detail < 3; detail++)
        {
            bool stats = (inspected || DetailedHud) && detail == 0;
            string text = detail <= 1 ? (inspected || DetailedHud ? plate.Name : plate.ShortName) : plate.ShortName;
            float nameWidth = detail <= 1 && (inspected || DetailedHud) ? plate.NameMeasure.X : plate.ShortMeasure.X;
            float width = Math.Max(nameWidth, stats ? plate.StatsMeasure.X : 0) + U(16);
            float height = Line(_strong, _nameSize) + U(6) + (stats ? Line(_body, _dataSize) + U(2) : 0);
            // Prefer placements centered on the actor.
            for (int lift = 0; lift < 3; lift++)
            {
                var rect = new Rect2(plate.Anchor.X - width / 2, plate.Rect.Position.Y - U(4) - height - lift * U(16), width, height);
                if (!Fits(rect, avoidMarchSilhouettes)) continue;
                plate.NameRect = rect; plate.ShownName = text; plate.ShowStats = stats;
                Reserve(rect); return;
            }
            // At compact height there may be no room above the heads. Keep identification
            // attached to the same actor below its feet, instead of hiding every selected name.
            var underfoot = new Rect2(plate.Anchor.X - width / 2, Math.Max(plate.Foot.Y + U(5), plate.Rect.End.Y + U(4)), width, height);
            if (Fits(underfoot, avoidMarchSilhouettes))
            {
                plate.NameRect = underfoot; plate.ShownName = text; plate.ShowStats = stats;
                Reserve(underfoot); return;
            }
            if (avoidMarchSilhouettes && !stats && TrySpatialSideChannel(index, underfoot.Size, underfoot.Position.Y,
                out var beside, avoidMarchSilhouettes: true))
            {
                plate.NameRect = beside; plate.ShownName = text; plate.ShowStats = stats;
                Reserve(beside); return;
            }
        }
    }

    private void PlaceNumbers()
    {
        Array.Clear(_numberCovered);
        _activeNumberTargets = 0;
        if (_spatial != null)
            foreach (var number in _numbers)
                if (number.Active) _activeNumberTargets |= 1 << number.Actor;
        int count = 0;
        for (int i = 0; i < NumberLimit; i++)
        {
            var number = _numbers[i];
            if (!number.Active) continue;
            _numberWasPrimary[i] = number.CoveragePass == 1;
            number.Visible = false; number.CoveragePass = 0;
            // This is a preview against identification only: no old second number reserves
            // space before a new/pending target gets its first opportunity.
            _numberWasSafe[i] = _actors[number.Actor].Projected && number.Candidate >= 0 &&
                NumberCandidateFits(number, number.Candidate, true, out _, out _, out _, out _);
            int at = count;
            while (at > 0 && NumberComesBefore(i, _numberOrder[at - 1]))
            {
                _numberOrder[at] = _numberOrder[at - 1]; at--;
            }
            _numberOrder[at] = i; count++;
        }
        // First offer coverage to EVERY eligible target (including previously pending ones).
        // A valid second from the previous frame may yield to another target's only number.
        for (int pass = 1; pass <= 2; pass++)
            for (int i = 0; i < count; i++)
            {
                var number = _numbers[_numberOrder[i]];
                if (number.Visible || (pass == 1 && _numberCovered[number.Actor])) continue;
                if (TryPlaceNumber(number))
                {
                    number.CoveragePass = pass;
                    _numberCovered[number.Actor] = true;
                }
            }
    }

    private bool NumberComesBefore(int left, int right)
    {
        bool primaryLeft = _numberWasSafe[left] && _numberWasPrimary[left];
        bool primaryRight = _numberWasSafe[right] && _numberWasPrimary[right];
        if (primaryLeft != primaryRight) return primaryLeft;
        if (_numberWasSafe[left] != _numberWasSafe[right]) return _numberWasSafe[left];
        var a = _numbers[left]; var b = _numbers[right];
        int Priority(int actor) => actor == Math.Clamp(SelectedMemberIndex, 0, 2) ? -2 : actor == _hovered ? -1 : actor;
        int priority = Priority(a.Actor).CompareTo(Priority(b.Actor));
        if (priority != 0) return priority < 0;
        if (a.At != b.At) return a.At < b.At;
        if (a.EventId != b.EventId) return a.EventId < b.EventId;
        return left < right;
    }

    private bool TryPlaceNumber(CombatNumber number)
    {
        if (!_actors[number.Actor].Projected)
        {
            number.Candidate = -1; number.Placement = "offscreen"; return false;
        }
        bool ambiguous = false;
        int previous = number.Candidate;
        if (previous >= 0 && Accept(previous, true)) return true;
        int candidateCount = _spatial == null ? LegacyNumberCandidates : SpatialStationaryCandidate + 1;
        for (int candidate = 0; candidate < candidateCount; candidate++)
            if (Accept(candidate, false)) return true;
        // Legibility first: a large number that finds no room steps down (and stays down) before giving up.
        while (number.Tier > 0 && number.Step < TierScale.Length - 1)
        {
            number.Step++;
            Resize(number);
            for (int candidate = 0; candidate < candidateCount; candidate++)
                if (Accept(candidate, false)) return true;
        }
        number.Candidate = -1;
        number.Placement = ambiguous ? "ambiguous-target" : "no-safe-space";
        return false;

        bool Accept(int candidate, bool keep)
        {
            if (!NumberCandidateFits(number, candidate, keep, out var travel, out var reservation, out var rise, out bool tie))
            { ambiguous |= tie; return false; }
            // Validate and reserve exactly the same padded channel. Do not Grow it again.
            _occupied[_occupiedCount++] = reservation;
            number.Travel = travel; number.Reservation = reservation; number.Rise = rise;
            number.Candidate = candidate; number.Visible = true;
            number.Placement = candidate == SpatialStationaryCandidate ? "stationary-side" : "placed";
            float age = Math.Clamp((float)((PresentationElapsed - number.At) / NumberLife), 0, 1);
            // Fast launch, soft landing; the whole travel stays inside the validated channel.
            float remaining = ImpactFeelOptions.ReduceMotion || BrassMotion.Reduced ? 0 : (1 - age) * (1 - age) * (1 - age);
            number.Rect = new Rect2(travel.Position + Vector2.Down * (rise * remaining),
                new Vector2(travel.Size.X, travel.Size.Y - rise));
            return true;
        }
    }

    private bool NumberCandidateFits(CombatNumber number, int candidate, bool keep,
        out Rect2 travel, out Rect2 reservation, out float rise, out bool ambiguous)
    {
        var actor = _actors[number.Actor];
        var size = new Vector2(number.Measure.X + U(23), Line(_strong, number.Size) + U(4));
        bool risingAbove = candidate is >= LegacyNumberCandidates and < SpatialStationaryCandidate;
        rise = candidate < 14 || risingAbove ? U(14) : 0;
        if (candidate == SpatialStationaryCandidate)
        {
            if (keep) travel = number.Travel;
            else if (!TrySpatialSideChannel(number.Actor, size, actor.Anchor.Y - size.Y * .65f, out travel, forNumber: true))
            {
                reservation = default;
                ambiguous = false;
                return false;
            }
        }
        else if (risingAbove)
        {
            int side = candidate - LegacyNumberCandidates;
            bool right = ((side % 2 == 0) == number.Heal);
            float x = right ? actor.Head.End.X + U(6) : actor.Head.Position.X - size.X - U(6);
            float y = actor.Anchor.Y - U(5) - size.Y - (side / 2) * (size.Y + U(5));
            travel = new Rect2(x, y - rise, size.X, size.Y + rise);
        }
        else if (candidate < 8)
        {
            int side = ((candidate % 2 == 0) == number.Heal) ? 1 : -1;
            float x = side > 0 ? actor.Head.End.X + U(6) : actor.Head.Position.X - size.X - U(6);
            float y = actor.Anchor.Y + U(5) + (candidate / 2) * (size.Y + U(5));
            travel = new Rect2(x, y - rise, size.X, size.Y + rise);
        }
        else
        {
            int local = (candidate - 8) % 6, offset = local % 3;
            float dx = offset == 0 ? 0 : U(offset == 1 ? -12 : 12);
            float x = actor.Head.GetCenter().X - size.X / 2 + dx;
            // An alive target already has its own HP/name above the head. Start outside
            // that attached stack, otherwise all three "above" candidates hit its HP.
            float top = actor.Head.Position.Y, bottom = actor.Head.End.Y;
            if (actor.Visible) { top = Math.Min(top, actor.Rect.Position.Y); bottom = Math.Max(bottom, actor.Rect.End.Y); }
            if (actor.ShownName.Length > 0) { top = Math.Min(top, actor.NameRect.Position.Y); bottom = Math.Max(bottom, actor.NameRect.End.Y); }
            float y = local < 3 ? top - U(6) - size.Y - rise : bottom + U(6);
            // The stationary fallback may use the remaining edge clearance instead of
            // insisting on the preferred gap outside the whole identification stack.
            // Only move the number; Fits still protects heads, HP/names and its margin.
            if (candidate >= 14 && _safe.Size.Y >= size.Y + U(6))
                y = Math.Clamp(y, _safe.Position.Y + U(3), _safe.End.Y - U(3) - size.Y);
            travel = new Rect2(x, y, size.X, size.Y + rise);
        }
        reservation = travel.Grow(U(3));
        ambiguous = false;
        if (!Fits(reservation)) return false;
        bool sideChannel = _spatial != null && (candidate < 8 || candidate >= LegacyNumberCandidates);
        if ((candidate is >= 8 and < LegacyNumberCandidates && !OwnsHorizontalBand(number.Actor, travel)) ||
            (sideChannel && !OwnsSideChannel(number.Actor, travel, rise, forNumber: true))) { ambiguous = true; return false; }
        // No interpolation through protected regions when the actor/camera moves. If the
        // swept envelope is blocked, search again and snap to a currently safe candidate.
        return !keep || !number.Reservation.HasArea() || Fits(number.Reservation.Merge(reservation));
    }

    // Keep the anchor of a falling target while its feedback is active. An expired corpse
    // has neither identification nor feedback to make a number in its vicinity ambiguous.
    private bool CompetesForAnchor(int slot, bool forNumber) => _actors[slot].Projected &&
        (!forNumber || _spatial == null || _actors[slot].Health > 0 || (_activeNumberTargets & (1 << slot)) != 0);

    private bool TrySpatialSideChannel(int target, Vector2 size, float preferredY, out Rect2 channel,
        bool forNumber = false, bool avoidMarchSilhouettes = false)
    {
        var actor = _actors[target];
        float padding = U(3), clearance = U(.02f);
        float bestCost = float.PositiveInfinity;
        var best = default(Rect2);
        PlaceInColumn(actor.Head.End.X + padding + clearance);
        PlaceInColumn(actor.Head.Position.X - size.X - padding - clearance);
        for (int i = 0; i < ActorLimit; i++)
        {
            if (ProtectsHead(_actors[i])) TryAdjacentColumns(_actors[i].Head);
            if (avoidMarchSilhouettes && _actors[i].MarchSilhouette.HasArea())
                TryAdjacentColumns(_actors[i].MarchSilhouette);
        }
        for (int i = 0; i < _occupiedCount; i++) TryAdjacentColumns(_occupied[i]);

        channel = best;
        return channel.HasArea();

        void TryAdjacentColumns(Rect2 obstacle)
        {
            PlaceInColumn(obstacle.End.X + padding + clearance);
            PlaceInColumn(obstacle.Position.X - size.X - padding - clearance);
        }

        void PlaceInColumn(float x)
        {
            if (x - padding < _safe.Position.X || x + size.X + padding > _safe.End.X) return;
            bool right = x > actor.Anchor.X;
            float nearEdgeX = right ? x : x + size.X;
            float gap = right ? nearEdgeX - actor.Head.End.X : actor.Head.Position.X - nearEdgeX;
            if (gap < padding || gap > U(96) || gap >= bestCost) return;
            float minY = _safe.Position.Y + padding, maxY = _safe.End.Y - size.Y - padding;
            if (!ClipToOwnedRows(target, nearEdgeX, size.Y, clearance, ref minY, ref maxY, forNumber)) return;
            Consider(Math.Clamp(preferredY, minY, maxY));
            // In a fixed column, the closest free row is the preferred row or an edge of an obstacle.
            for (int i = 0; i < ActorLimit; i++)
            {
                if (ProtectsHead(_actors[i])) ConsiderEdges(_actors[i].Head);
                if (avoidMarchSilhouettes && _actors[i].MarchSilhouette.HasArea())
                    ConsiderEdges(_actors[i].MarchSilhouette);
            }
            for (int i = 0; i < _occupiedCount; i++) ConsiderEdges(_occupied[i]);

            void ConsiderEdges(Rect2 obstacle)
            {
                if (x - padding >= obstacle.End.X || x + size.X + padding <= obstacle.Position.X) return;
                Consider(obstacle.End.Y + padding + clearance);
                Consider(obstacle.Position.Y - size.Y - padding - clearance);
            }

            void Consider(float y)
            {
                if (y < minY || y > maxY) return;
                float cost = Math.Abs(y - preferredY) + gap;
                if (cost >= bestCost) return;
                var rect = new Rect2(x, y, size.X, size.Y);
                if (!Fits(rect.Grow(padding), avoidMarchSilhouettes) || !OwnsSideChannel(target, rect, forNumber: forNumber))
                    return;
                best = rect;
                bestCost = cost;
            }
        }
    }

    private bool ClipToOwnedRows(int target, float edgeX, float height, float clearance, ref float minY, ref float maxY, bool forNumber)
    {
        var anchor = _actors[target].Anchor;
        for (int i = 0; i < ActorLimit; i++)
        {
            if (i == target || !CompetesForAnchor(i, forNumber)) continue;
            var other = _actors[i].Anchor;
            var axis = anchor - other;
            var midpoint = (anchor + other) / 2;
            float horizontal = (edgeX - midpoint.X) * axis.X;
            // The perpendicular bisector bounds the rows whose near edge is closer to this actor.
            if (axis.Y > 0) minY = Math.Max(minY, midpoint.Y - height / 2 - horizontal / axis.Y + clearance);
            else if (axis.Y < 0) maxY = Math.Min(maxY, midpoint.Y - height / 2 - horizontal / axis.Y - clearance);
            else if (horizontal <= 0) return false;
        }
        return minY <= maxY;
    }

    private bool OwnsSideChannel(int target, Rect2 rect, float rise = 0, bool forNumber = false)
    {
        var anchor = _actors[target].Anchor;
        var nearEdge = new Vector2(rect.Position.X > anchor.X ? rect.Position.X : rect.End.X, rect.GetCenter().Y);
        if (rise == 0) return IsClosest(nearEdge);
        // Each ownership boundary is linear along the rise. Both ends must belong to the same target.
        var halfRise = Vector2.Down * (rise / 2);
        return IsClosest(nearEdge - halfRise) && IsClosest(nearEdge + halfRise);

        bool IsClosest(Vector2 point)
        {
            float distance = anchor.DistanceSquaredTo(point);
            for (int i = 0; i < ActorLimit; i++)
                if (i != target && CompetesForAnchor(i, forNumber) && _actors[i].Anchor.DistanceSquaredTo(point) <= distance)
                    return false;
            return true;
        }
    }

    private bool OwnsHorizontalBand(int target, Rect2 rect)
    {
        var head = _actors[target].Head;
        float overlap = Math.Max(0, Math.Min(rect.End.X, head.End.X) - Math.Max(rect.Position.X, head.Position.X));
        if (overlap < rect.Size.X / 2) return false;
        float center = rect.GetCenter().X, distance = Math.Abs(center - head.GetCenter().X);
        for (int i = 0; i < ActorLimit; i++)
        {
            if (i == target || !CompetesForAnchor(i, forNumber: true)) continue;
            // An equal abscissa or a distance tie is ambiguous, never broken by actor index.
            if (Math.Abs(center - _actors[i].Head.GetCenter().X) <= distance + U(.01f)) return false;
        }
        return true;
    }

    public override void _Draw()
    {
        if (_strong == null || _simulation == null) return;
        if (_bossRect.HasArea()) DrawBoss();
        for (int i = 0; i < ActorLimit; i++) if (_actors[i].Visible) DrawPlate(i);
        foreach (var number in _numbers) if (number.Visible) DrawNumber(number);
    }

    private void DrawPlate(int index)
    {
        var plate = _actors[index]; var rect = plate.Rect;
        DrawRect(rect, BrassUi.Soot);
        float y = plate.NameRect.Position.Y + U(3);
        if (plate.ShownName.Length > 0)
        {
            DrawRect(plate.NameRect, BrassUi.Soot);
            DrawString(_strong, new Vector2(plate.NameRect.Position.X + U(8), y + _strong.GetAscent(_nameSize)), plate.ShownName,
                HorizontalAlignment.Left, -1, _nameSize, BrassUi.Linen);
            y += Line(_strong, _nameSize) + U(2);
        }
        if (plate.ShowStats)
        {
            DrawString(_body, new Vector2(plate.NameRect.Position.X + U(8), y + _body.GetAscent(_dataSize)), plate.Stats,
                HorizontalAlignment.Left, -1, _dataSize, BrassUi.Paper);
            y += Line(_body, _dataSize) + U(2);
        }
        float vitalWidth = U(plate.Enemy ? 52 : 72);
        var origin = new Vector2(rect.GetCenter().X - vitalWidth / 2, rect.Position.Y + U(3));
        if (!plate.Enemy)
        {
            DrawTextureRect(_roles[index], new Rect2(origin, Vector2.One * U(14)), false);
            origin.X += U(20);
        }
        DrawMeter(new Rect2(origin + new Vector2(0, U(4)), new Vector2(U(52), U(7))), plate.Health, plate.MaxHealth, plate.Enemy);
        if (plate.Inspected || index == _hovered)
        {
            // A short, open bracket identifies selection without surrounding every plate in gold.
            DrawLine(rect.Position, rect.Position + Vector2.Right * U(12), BrassUi.Linen, U(2));
            DrawLine(rect.Position, rect.Position + Vector2.Down * U(8), BrassUi.Linen, U(2));
        }
        if (plate.Shielded)
            DrawLine(origin + new Vector2(0, U(13)), origin + new Vector2(U(52), U(13)), BrassUi.Linen, U(2));
    }

    private void DrawMeter(Rect2 rect, float hp, float max, bool enemy)
    {
        DrawRect(rect.Grow(U(1)), BrassUi.Paper.Darkened(.45f));
        DrawRect(rect, BrassUi.Tobacco);
        float fill = max > 0 ? Math.Clamp(hp / max, 0, 1) : 0;
        DrawRect(new Rect2(rect.Position, new Vector2(rect.Size.X * fill, rect.Size.Y)), enemy ? BrassUi.Linen : BrassUi.Ether);
        // The filled edge and empty track convey health even without hue discrimination.
        if (fill > 0 && fill < 1)
            DrawLine(rect.Position + Vector2.Right * rect.Size.X * fill, rect.Position + new Vector2(rect.Size.X * fill, rect.Size.Y), BrassUi.Soot, U(1));
    }

    private void DrawBoss()
    {
        var plate = _actors[_boss]; var rect = _bossRect;
        DrawRect(rect, BrassUi.Soot);
        var origin = rect.Position + new Vector2(U(9), U(4));
        DrawString(_strong, origin + Vector2.Down * _strong.GetAscent(_nameSize), plate.Name, HorizontalAlignment.Left, -1, _nameSize, BrassUi.Linen);
        DrawString(_body, new Vector2(rect.End.X - U(9) - plate.StatsMeasure.X, origin.Y + _body.GetAscent(_dataSize)), plate.Stats,
            HorizontalAlignment.Left, -1, _dataSize, BrassUi.Paper);
        DrawMeter(new Rect2(rect.Position + new Vector2(U(9), Line(_strong, _nameSize) + U(9)), new Vector2(rect.Size.X - U(18), U(7))), plate.Health, plate.MaxHealth, true);
    }

    private void DrawNumber(CombatNumber number)
    {
        var rect = number.Rect;
        float progress = (float)((PresentationElapsed - number.HitAt) / NumberLife);
        float alpha = 1 - Math.Clamp((progress - .75f) / .25f, 0, 1);
        // Tier colour: lethal/boss numbers burn brass-gold, the rest stay linen (heals jade).
        var color = number.Heal ? BrassUi.Ether.Lightened(.25f) : number.Tier == 2 ? BrassUi.Brass.Lightened(.35f) : BrassUi.Linen;
        // Pop: start small, overshoot to the reserved size, settle at 92 %. Drawing never
        // leaves number.Rect, so the placement guarantees for targets and HP still hold. Larger tiers
        // punch from further; a merged blow bumps the grown number again.
        bool still = ImpactFeelOptions.ReduceMotion || BrassMotion.Reduced;
        float scale = still ? 1 : NumberPop(progress, number.Ids.Count > 1 ? .84f : number.Tier == 0 ? .70f : .55f);
        if (!ImpactFeelOptions.ReduceFlashes && progress < .12f)
            color = color.Lerp(Colors.White, 1 - Math.Clamp(progress / .12f, 0, 1));
        color.A = alpha;
        var center = rect.GetCenter();
        DrawSetTransform(center - center * scale, 0, Vector2.One * scale);
        var background = BrassUi.Soot; background.A = alpha;
        DrawRect(rect, background);
        var marker = rect.Position + new Vector2(U(8), rect.Size.Y / 2);
        if (number.Heal)
        {
            DrawLine(marker - Vector2.Right * U(3), marker + Vector2.Right * U(3), color, U(2));
            DrawLine(marker - Vector2.Down * U(3), marker + Vector2.Down * U(3), color, U(2));
        }
        else
        {
            DrawLine(marker + new Vector2(-U(3), U(3)), marker + new Vector2(U(3), -U(3)), color, U(2));
            // A cross marks the killing blow, so its tier also reads without colour.
            if (number.Lethal) DrawLine(marker + new Vector2(-U(3), -U(3)), marker + new Vector2(U(3), U(3)), color, U(2));
        }
        DrawString(_strong, rect.Position + new Vector2(U(17), U(2) + _strong.GetAscent(number.Size)), number.Text,
            HorizontalAlignment.Left, -1, number.Size, color);
        DrawSetTransform(Vector2.Zero, 0, Vector2.One);
    }

    /// <summary>Scale of a combat number over its life; never above 1 so it stays inside its rect.</summary>
    internal static float NumberPop(float progress, float start = .70f)
    {
        const float rest = .92f;
        if (progress <= 0) return start;
        if (progress < .09f) return Mathf.Lerp(start, 1f, 1 - (1 - progress / .09f) * (1 - progress / .09f));
        if (progress < .22f) return Mathf.Lerp(1f, rest, Mathf.SmoothStep(0, 1, (progress - .09f) / .13f));
        return rest;
    }
}
