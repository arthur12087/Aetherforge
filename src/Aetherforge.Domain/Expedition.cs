using System;
using System.Collections.Generic;

namespace Aetherforge.Domain;

public enum ExpeditionPhase { March, Combat, Loot, Complete, Defeat, Retreated, FarmComplete }
public enum ExpeditionRuleset { Legacy, SpatialC2 }

public sealed class ExpeditionEnemy
{
    public string Kind { get; }
    public string Name { get; }
    public float MaxHealth { get; }
    public float Health { get; internal set; }

    internal ExpeditionEnemy(string kind, string name, float health)
    {
        Kind = kind;
        Name = name;
        MaxHealth = Health = health;
    }
}

public sealed class ExpeditionEvent
{
    public int Id { get; }
    public string Kind { get; }
    public int Actor { get; }
    public int Target { get; }
    public float Amount { get; }
    public double At { get; }
    public string Message { get; }
    public ExpeditionSpatialEvent? Spatial { get; }

    internal ExpeditionEvent(int id, string kind, int actor, int target, float amount, double at, string message,
        ExpeditionSpatialEvent? spatial = null)
    {
        Id = id; Kind = kind; Actor = actor; Target = target;
        Amount = amount; At = at; Message = message; Spatial = spatial;
    }
}

/// <summary>
/// Local, deterministic route with session progression, but no persistent state. Advance consumes all valid
/// time until a terminal state or requested management stop, in steps of at most 50 ms and at exact action boundaries.
/// March speed is 2.4 units/s. Loot is a two-second rest, including treatment of living
/// members by the living healer at its end. Reset starts a new session (including event IDs).
/// </summary>
public sealed partial class ExpeditionSimulation
{
    public const float InfusionAmount = 42;
    public const double InfusionRecharge = 4;
    public const float InfusionHealthThreshold = .72f;
    public const float RestHealingFraction = .2f;
    public const float ShieldDamageMultiplier = .35f;
    public const double ShieldDuration = 4;
    public const double ShieldRecharge = 12;
    private static readonly string[] StageNames = { "Entrada", "Trilhos", "Pressão", "Ninho", "Fornalha" };
    private static readonly double[] Legs = { 16, 22, 18, 24, 28 };
    private static readonly double[] HeroIntervals = { 1.6, 1.25, 2.4 };
    private const int EventLimit = 128;
    private const double Speed = 2.4;
    private readonly List<ExpeditionEnemy> _enemies = new List<ExpeditionEnemy>();
    private readonly List<ExpeditionEvent> _events = new List<ExpeditionEvent>();
    private readonly IReadOnlyList<ExpeditionEnemy> _enemyView;
    private readonly IReadOnlyList<ExpeditionEvent> _eventView;
    private readonly double[] _heroNext = new double[3];
    private readonly double[] _enemyNext = new double[2];
    private readonly int[] _enemySwings = new int[2];
    private double _phaseBeganAt;
    private double _phaseEndsAt;
    private double _marchFrom;
    private double _shieldUntil;
    private double _shieldReadyAt;
    private double _healReadyAt;
    private int _nextEventId;

    public List<PartyMember> Party { get; private set; } = StarterParty.Create();
    public ExpeditionRewards Rewards { get; private set; }
    public float CurrentInfusionAmount => Party[2].Stats.InfusionPotential;
    public IReadOnlyList<ExpeditionEnemy> Enemies => _enemyView;
    public IReadOnlyList<ExpeditionEvent> Events => _eventView;
    public ExpeditionPhase Phase { get; private set; }
    public int StageIndex { get; private set; }
    public string StageName => StageNames[StageIndex];
    public double Distance { get; private set; }
    public double EncounterAt { get; private set; }
    public double Elapsed { get; private set; }
    public double PhaseTime => Elapsed - _phaseBeganAt;
    public int Victories { get; private set; }
    private bool _paused;
    /// <summary>Legacy adapter; new clients use Execute(SetPaused) for a typed result.</summary>
    public bool Paused { get => _paused; set { Execute(NewRouteCommand(RouteAction.SetPaused,value)); } }
    public double ShieldCooldown => _spatial != null ? SpatialSeconds(_spatial.ShieldReady) : Math.Max(0, _shieldReadyAt - Elapsed);
    public double ShieldRemaining => _spatial != null ? SpatialSeconds(_spatial.ShieldEnds) : Math.Max(0, _shieldUntil - Elapsed);
    public double HealCooldown => _spatial != null ? SpatialSeconds(_spatial.HealReady) : Math.Max(0, _healReadyAt - Elapsed);

    private double SpatialSeconds(long deadline) => (double)Math.Max(0, deadline - _spatial!.Now) / UsPerSecond;
    public string LastEvent { get; private set; } = "";

    /// <summary>Attack cadence used by this local route, in simulation seconds.</summary>
    public double GetAttackInterval(int memberIndex)
    {
        if (memberIndex < 0 || memberIndex >= HeroIntervals.Length) throw new ArgumentOutOfRangeException(nameof(memberIndex));
        return HeroIntervals[memberIndex];
    }

    private ExpeditionSimulation(bool empty)
    {
        Rewards = new ExpeditionRewards();
        _enemyView = _enemies.AsReadOnly();
        _eventView = _events.AsReadOnly();
    }

    public ExpeditionSimulation(uint rewardSeed = ExpeditionRewards.DefaultSeed, IExpeditionCheckpointSink? checkpointSink=null)
        : this(ExpeditionRuleset.Legacy, rewardSeed, checkpointSink) { }

    public ExpeditionSimulation(ExpeditionRuleset ruleset, uint rewardSeed,
        IExpeditionCheckpointSink? checkpointSink = null) : this(true)
    {
        if (!Enum.IsDefined(typeof(ExpeditionRuleset), ruleset)) throw new ArgumentOutOfRangeException(nameof(ruleset));
        Ruleset = ruleset;
        Rewards = new ExpeditionRewards(rewardSeed);
        _checkpointSink = checkpointSink ?? VolatileExpeditionCheckpointSink.Instance;
        ResetCore();
        ObserveLegacyParty();
    }

    public void Reset() => Execute(NewRouteCommand(RouteAction.ResetSession));

    private void ResetCore()
    {
        SessionId=Guid.NewGuid().ToString("N"); AttemptId=0; StateRevision=InventoryRevision=0;
        _operations.Clear();
        Party.Clear();
        Party.AddRange(StarterParty.Create());
        Rewards.Reset();
        if (Ruleset == ExpeditionRuleset.SpatialC2) _spatial = new SpatialState();
        RestartCore();
    }

    /// <summary>New route attempt in the same session: preserve XP, currency, loot and random state.</summary>
    public void RestartRoute() => Execute(NewRouteCommand(RouteAction.RestartRoute));

    private void RestartCore()
    {
        if (_spatial != null) _spatial.ResetSeries();
        BeginAttempt(0);
    }

    private void BeginAttempt(int startStage)
    {
        AttemptId=checked(AttemptId+1);
        Management=ExpeditionManagement.None;
        foreach (var member in Party) member.Health=member.MaxHealth;
        Rewards.BeginAttempt();
        _events.Clear();
        _nextEventId = 0;
        StageIndex = startStage;
        Victories = 0;
        Elapsed = Distance = _phaseBeganAt = _phaseEndsAt = 0;
        _shieldUntil = _shieldReadyAt = _healReadyAt = 0;
        _paused = false;
        Array.Clear(_heroNext, 0, _heroNext.Length);
        _spatial?.BeginAttempt(startStage);
        BeginMarch();
        if (_spatial != null) EmitSpatial("AttemptStarted", reason: "BeginAttempt");
    }

    /// <exception cref="ArgumentOutOfRangeException">Delta must be finite and nonnegative, even while paused.</exception>
    public void Advance(double delta) => AdvanceDetailed(delta);

    private void AdvanceStep(double until)
    {
        ClampParty();
        if (FirstLivingHero() < 0)
        {
            ChangePhase(ExpeditionPhase.Defeat, "A equipe caiu");
            return;
        }

        var next = Math.Min(until, Elapsed + .05);
        if (Phase == ExpeditionPhase.Combat)
        {
            for (var i = 0; i < 3; i++)
                if (Party[i].Health > 0) next = Math.Min(next, Math.Max(Elapsed, _heroNext[i]));
            for (var i = 0; i < _enemies.Count; i++)
                if (_enemies[i].Health > 0) next = Math.Min(next, _enemyNext[i]);
            if (NeedsHealing()) next = Math.Min(next, Math.Max(Elapsed, _healReadyAt));
        }
        else next = Math.Min(next, _phaseEndsAt);

        Elapsed = next;
        if (Phase == ExpeditionPhase.March)
        {
            Distance = Math.Min(EncounterAt, _marchFrom + (Elapsed - _phaseBeganAt) * Speed);
            if (Elapsed >= _phaseEndsAt) BeginCombat();
        }
        else if (Phase == ExpeditionPhase.Loot)
        {
            if (Elapsed >= _phaseEndsAt) EndRest();
        }
        else TickCombat();
    }

    public bool ActivateShield()
    {
        if (_spatial != null)
            return TryActivateShield(new ShieldCommand(Guid.NewGuid().ToString("N"), SessionId, AttemptId)).Outcome == CommandOutcome.Applied;
        EnterMutation();
        try
        {
            if (Paused || Phase != ExpeditionPhase.Combat || Party[0].Health <= 0 || ShieldCooldown > 0) return false;
            var candidate = CloneState();
            if (candidate.ApplyManualShield() != ExpeditionCode.Applied) return false;
            candidate.StateRevision = checked(StateRevision + 1);
            return Publish(candidate);
        }
        finally { ExitMutation(); }
    }

    public void Retreat() => Execute(NewRouteCommand(RouteAction.Retreat));

    private bool Terminal => Phase == ExpeditionPhase.Complete || Phase == ExpeditionPhase.Defeat ||
        Phase == ExpeditionPhase.Retreated || Phase == ExpeditionPhase.FarmComplete;

    private void BeginMarch()
    {
        _marchFrom = Distance;
        EncounterAt = Distance + Legs[StageIndex];
        SpawnEncounter();
        ChangePhase(ExpeditionPhase.March, "Marcha: " + StageName);
        _phaseEndsAt = Elapsed + Legs[StageIndex] / Speed;
        if (_spatial != null) BeginSpatialMarch();
    }

    private void SpawnEncounter()
    {
        _enemies.Clear();
        switch (StageIndex)
        {
            case 0: AddEnemy("rat", "Rato de escória", 100); AddEnemy("rat", "Rato de fuligem", 90); break;
            case 1: AddEnemy("scavenger", "Catador dos trilhos", 140); AddEnemy("rat", "Rato dos trilhos", 100); break;
            case 2: AddEnemy("sentry", "Sentinela de pressão", 180); AddEnemy("drone", "Drone de inspeção", 120); break;
            case 3: AddEnemy("watcher", "Vigia do ninho", 180); AddEnemy("scavenger", "Catador do ninho", 150); break;
            default: AddEnemy("foreman", "Capataz da Fornalha", 420); AddEnemy("drone", "Drone da fornalha", 100); break;
        }
        Array.Clear(_enemySwings, 0, _enemySwings.Length);
    }

    private void AddEnemy(string kind, string name, float hp) => _enemies.Add(new ExpeditionEnemy(kind, name, hp));

    private void BeginCombat()
    {
        Distance = EncounterAt;
        ChangePhase(ExpeditionPhase.Combat, "Encontro: " + StageName);
        for (var i = 0; i < 3; i++) _heroNext[i] = Elapsed + .4 + i * .2;
        for (var i = 0; i < _enemies.Count; i++) _enemyNext[i] = Elapsed + 1 + i * .35;
    }

    private void TickCombat()
    {
        // Ties resolve tank, DPS, healer, then enemies in formation order.
        // A killing blow therefore cancels that enemy's pending attack.
        for (var actor = 0; actor < 3; actor++)
        {
            if (Party[actor].Health <= 0 || _heroNext[actor] > Elapsed) continue;
            _heroNext[actor] += HeroIntervals[actor];
            var target = FirstLivingEnemy();
            if (target < 0) break;
            var enemy = _enemies[target];
            var amount = Math.Min(enemy.Health, Math.Max(1, Party[actor].Attack - Armor(enemy.Kind)));
            Emit("attack", actor, 3 + target, amount, Party[actor].Name + " ataca " + enemy.Name);
            enemy.Health = Math.Max(0, enemy.Health - amount);
            Emit("hurt", actor, 3 + target, amount, enemy.Name + " sofreu dano");
            if (enemy.Health == 0) Emit("kill", actor, 3 + target, 0, enemy.Name + " caiu");
        }
        if (FirstLivingEnemy() < 0)
        {
            CreditStageVictory();
            if (StageIndex == 4) ChangePhase(ExpeditionPhase.Complete, "Rota concluída; cinco encontros vencidos");
            else BeginLoot();
            return;
        }

        for (var actor = 0; actor < _enemies.Count; actor++)
        {
            var enemy = _enemies[actor];
            if (enemy.Health <= 0 || _enemyNext[actor] > Elapsed) continue;
            _enemyNext[actor] += EnemyInterval(enemy.Kind);
            var target = FirstLivingHero();
            if (target < 0) break;
            _enemySwings[actor]=checked(_enemySwings[actor]+1);
            // Drones harass the gunner; watchers pressure the healer every third blow.
            var flank = enemy.Kind == "drone" ? 1 : enemy.Kind == "watcher" ? 2 : -1;
            if (flank >= 0 && _enemySwings[actor] % 3 == 0 && Party[flank].Health > 0) target = flank;
            var member = Party[target];
            var damage = Math.Max(1, EnemyAttack(enemy.Kind) - member.Defense);
            if (target == 0 && ShieldRemaining > 0) damage *= ShieldDamageMultiplier;
            damage = Math.Min(member.Health, damage);
            Emit("attack", 3 + actor, target, damage, enemy.Name + " golpeia " + member.Name);
            member.Health = Math.Max(0, member.Health - damage);
            Emit("hurt", 3 + actor, target, damage, member.Name + " sofreu dano");
            if (member.Health == 0) Emit("kill", 3 + actor, target, 0, member.Name + " caiu");
        }

        if (FirstLivingHero() < 0) ChangePhase(ExpeditionPhase.Defeat, "A equipe caiu");
        else if (HealCooldown == 0 && NeedsHealing())
        {
            var target = 0;
            var lowest = 1f;
            for (var i = 0; i < 3; i++)
                if (Party[i].Health > 0 && Party[i].Health / Party[i].MaxHealth < lowest)
                { target = i; lowest = Party[i].Health / Party[i].MaxHealth; }
            Heal(target, CurrentInfusionAmount, "Infusão Etérea");
            _healReadyAt = Elapsed + InfusionRecharge;
        }
    }

    private void CreditStageVictory()
    {
        var reward = Rewards.CreditVictory(StageIndex, Party, AttemptId);
        if (reward == null) return;
        Victories = checked(Victories + 1);
        if (reward.Drop != null) InventoryRevision = checked(InventoryRevision + 1);
        bool sameExperience = true;
        for (int i = 1; i < Party.Count; i++)
            if (reward.ExperienceGranted[i] != reward.ExperienceGranted[0]) sameExperience = false;
        string experienceText = sameExperience ? reward.ExperienceGranted[0]+" XP por integrante" : "XP distribuída conforme o limite de cada integrante";
        Emit("reward", 0, 0, reward.Coins, $"Vitória: {experienceText} · {reward.Coins} moedas · {reward.Scrap} sucatas");
        for (int i = 0; i < Party.Count; i++)
            if (reward.LevelsGained[i] > 0) Emit("level", i, i, Party[i].Progression.Level, Party[i].Name+" alcançou o nível "+Party[i].Progression.Level);
        if (reward.Drop != null) Emit("drop", 0, 0, 1, "Obtido: "+reward.Drop.Name);
    }

    private void BeginLoot()
    {
        ChangePhase(ExpeditionPhase.Loot, "Encontro vencido; ganhos da sessão recebidos · descanso de 2s");
        _phaseEndsAt = Elapsed + 2;
        if (Management == ExpeditionManagement.Requested) Management = ExpeditionManagement.Active;
    }

    private bool NeedsHealing()
    {
        if (Party[2].Health <= 0) return false;
        for (var i = 0; i < 3; i++)
            if (Party[i].Health > 0 && Party[i].Health <= Party[i].MaxHealth * InfusionHealthThreshold) return true;
        return false;
    }

    private void EndRest()
    {
        if (Party[2].Health > 0)
            for (var i = 0; i < 3; i++)
                if (Party[i].Health > 0 && Party[i].Health < Party[i].MaxHealth)
                    Heal(i, Party[i].MaxHealth * RestHealingFraction, "Tratamento após 2s de descanso");
        StageIndex=checked(StageIndex+1);
        BeginMarch();
    }

    private void Heal(int target, float amount, string message)
    {
        amount = Math.Min(amount, Party[target].MaxHealth - Party[target].Health);
        Party[target].Health += amount;
        Emit("heal", 2, target, amount, message);
    }

    private int FirstLivingHero()
    {
        for (var i = 0; i < 3; i++) if (Party[i].Health > 0) return i;
        return -1;
    }

    private int FirstLivingEnemy()
    {
        for (var i = 0; i < _enemies.Count; i++) if (_enemies[i].Health > 0) return i;
        return -1;
    }

    private void ClampParty()
    {
        foreach (var member in Party)
            member.Health = float.IsNaN(member.Health) ? 0 : Math.Max(0, Math.Min(member.MaxHealth, member.Health));
    }

    private void ChangePhase(ExpeditionPhase phase, string message)
    {
        if (_spatial != null && Phase == ExpeditionPhase.Combat && phase != ExpeditionPhase.Combat)
            _spatial.PendingShields = Array.Empty<ShieldCommand>();
        Phase = phase;
        if (Terminal) Management=ExpeditionManagement.None;
        _phaseBeganAt = Elapsed;
        // Route transitions are anchored to the guard, the formation's reference actor.
        Emit("phase", 0, 0, 0, message);
    }

    private void Emit(string kind, int actor, int target, float amount, string message, ExpeditionSpatialEvent? spatial = null)
    {
        LastEvent = message;
        if (_events.Count == EventLimit) _events.RemoveAt(0);
        _nextEventId=checked(_nextEventId+1);
        _events.Add(new ExpeditionEvent(_nextEventId, kind, actor, target, amount, Elapsed, message, spatial));
    }

    private static float Armor(string kind) => kind == "sentry" ? 4 : kind == "foreman" ? 3 : kind == "scavenger" ? 1 : 0;
    private static float EnemyAttack(string kind) => kind == "rat" ? 17 : kind == "scavenger" ? 22 : kind == "sentry" ? 25 : kind == "drone" ? 19 : kind == "watcher" ? 24 : 31;
    private static double EnemyInterval(string kind) => kind == "rat" ? 1.8 : kind == "scavenger" ? 2.2 : kind == "sentry" ? 2.4 : kind == "drone" ? 1.7 : kind == "watcher" ? 2.3 : 2.5;
}
