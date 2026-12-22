using System;
using Aetherforge.Domain;
using Godot;

public partial class ExpeditionView
{
    private CombatPresentationCoordinator? _presentation;
    private CombatPresentationCoordinator.Checkpoint? _manualCheckpoint;
    private ExpeditionAudio? _spatialAudio;
    private Vector2I? _spatialStageSize;
    private string _spatialHeadline = "Equipe em marcha";
    private bool SpatialTest => Simulation.Ruleset == ExpeditionRuleset.SpatialC2;
    internal bool SpatialManualClock { get; set; }
    internal CombatPresentationCoordinator Presentation => _presentation!;
    internal ExpeditionAudio SpatialAudio => _spatialAudio!;
    internal string PresentedStageTitle => _stageTitle.Text;
    internal string PresentedStageEvent => _stageEvent.Text;

    /// <param name="level">Starting party level: 1 is a fresh party, 20 the prepared one.</param>
    internal void ConfigureSpatialTest(int level, Vector2I? stageSize)
    {
        Simulation = new ExpeditionSimulation(ExpeditionRuleset.SpatialC2, ExpeditionRewards.DefaultSeed);
        _spatialStageSize = stageSize;
        if (level > 1)
            foreach (var member in Simulation.Party) member.GainExperience(CharacterProgression.SpentExperience(level));
    }

    private void BindSpatialPresentation()
    {
        _spatialAudio = new ExpeditionAudio { Name = "SpatialExpeditionAudio" };
        _spatialAudio.Bind(Simulation);
        AddChild(_spatialAudio);
        _presentation = new CombatPresentationCoordinator(Simulation, PresentSpatial);
        AdvanceSpatialFrame(0);
    }

    internal PresentationBatch AdvanceSpatialFrame(double seconds, bool hidden = false) => Presentation.Tick(seconds, hidden);

    private void PresentSpatial(PresentationBatch batch)
    {
        if (batch.Reset)
        {
            _snapVitals = true;
            _lastEventId = -1;
            _recent.Clear();
            _spatialHeadline = batch.View.Phase == ExpeditionPhase.March ? "Equipe em marcha" : "Expedição sincronizada";
        }

        Stage.PresentSpatial(batch);
        _spatialAudio!.Present(batch, Presentation.ShouldPlay);
        RenderState(batch.View, batch.Confirmed);
        // A terminal result stays on screen during the visual tail and waiting period.
        if (batch.View.Spatial!.TerminalResult is { } result)
        {
            string phase = result.Phase switch
            {
                ExpeditionPhase.Complete => "Rota concluída",
                ExpeditionPhase.FarmComplete => "Encontro concluído",
                ExpeditionPhase.Defeat => "Equipe derrotada",
                _ => "Recuo concluído"
            };
            SetText(_stageEvent, $"{phase} · {batch.View.Victories}/5 vitórias · {batch.View.Coins} moedas · {batch.View.Components} componentes");
        }
        else if (batch.View.Spatial.Hold != ExpeditionHold.None)
            SetText(_stageEvent, $"Combate interrompido · {batch.View.Spatial.Hold}");
        else
        {
            foreach (var entry in batch.Confirmed) ReadSpatialHeadline(batch.View, entry);
            SetText(_stageEvent, batch.Gap || batch.Summarized > 0
                ? _spatialHeadline + " · Histórico resumido" : _spatialHeadline);
        }
    }

    private void ReadSpatialHeadline(ExpeditionReadModel view, ExpeditionEvent entry)
    {
        if (entry.Spatial is { } spatial && spatial.EncounterId != view.Spatial!.EncounterId) return;
        if (entry.Kind is "phase" or "heal") _spatialHeadline = entry.Message;
        else if (entry.Kind == "ShieldActivated") _spatialHeadline = "Guarda protegido";
        else if (entry.Kind == "ActionStarted" && entry.Spatial?.Action?.Profile == ExpeditionActionProfile.ForemanHeavy)
            _spatialHeadline = "Capataz prepara golpe pesado";
        else if (entry.Kind == "ActionResolved" && entry.Spatial is { EffectiveAmount: > 0 } impact)
        {
            string name = entry.Target < 3 ? view.Members[entry.Target].Name : view.SpatialEnemies[entry.Target - 3].Name;
            string sign = impact.HealthAfter > impact.HealthBefore ? "+" : "−";
            _spatialHeadline = $"{name} · {sign}{Math.Ceiling(impact.EffectiveAmount):0} HP";
        }
    }

    internal bool RestorePresentation(CombatPresentationCoordinator.Checkpoint checkpoint)
    {
        _rewardUntil = 0;
        _lastRewardId = checkpoint.Simulation.View.RewardSequence;
        _rewardNotice.Visible = false;
        EquipmentSelection.Invalidate();
        return Presentation.Restore(checkpoint);
    }

    private void SpatialContinueOrPause()
    {
        var view = Simulation.ReadView();
        var spatial = view.Spatial!;
        if (spatial.Hold is ExpeditionHold.NavigationBlocked or ExpeditionHold.NavigationBudgetExceeded)
            ExecuteRoute(RouteAction.ResumeNavigation);
        else if (spatial.Hold == ExpeditionHold.DefeatFloor || view.Phase == ExpeditionPhase.Retreated)
            ResetSimulation();
        else if (Simulation.IsTerminal && spatial.ContinuationHeld)
        {
            if (spatial.StopAtEnd)
                Simulation.Execute(new ContinuationCommand(Guid.NewGuid().ToString("N"), view.SessionId,
                    view.AttemptId, ContinuationAction.StopAtEnd, enabled: false));
            Simulation.Execute(new ContinuationCommand(Guid.NewGuid().ToString("N"), view.SessionId,
                view.AttemptId, ContinuationAction.ContinueRoute));
        }
        else if (view.Management != ExpeditionManagement.Active)
            ExecuteRoute(RouteAction.SetPaused, !view.Paused);
    }
}
