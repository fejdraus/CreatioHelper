using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.ViewModels;

public sealed record CleanupOptionsChoice(bool EmptyJournals, bool EmptyProcessState, bool CollectOrphans, CleanupAfterRun AfterRun, CleanupBrokerChoice Broker, bool RunStepsNow);

public sealed partial class CleanupOptionsViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _emptyJournals;

    [ObservableProperty]
    private bool _emptyProcessState;

    [ObservableProperty]
    private bool _collectOrphans;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AfterNothing), nameof(AfterRebuild), nameof(AfterShrinkThenRebuild), nameof(AfterShrinkRebuildShrink), nameof(BrokerChoiceEnabled), nameof(CanRunStepsNow))]
    private CleanupAfterRun _afterRun;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BrokerLeave), nameof(BrokerCloseDead), nameof(BrokerReset))]
    private CleanupBrokerChoice _broker;

    [ObservableProperty]
    private string _brokerStateText = "reading the size of Service Broker conversations...";

    public CleanupOptionsViewModel(bool emptyJournals, bool emptyProcessState, bool collectOrphans, CleanupAfterRun afterRun, CleanupBrokerChoice broker, bool idle)
    {
        _emptyJournals = emptyJournals;
        _emptyProcessState = emptyProcessState;
        _collectOrphans = collectOrphans;
        _afterRun = afterRun;
        _broker = broker;
        Idle = idle;
    }

    public bool Idle { get; }

    public bool CanRunStepsNow => Idle && AfterRun != CleanupAfterRun.Nothing;

    public bool BrokerChoiceEnabled => CleanupMaintenanceChoices.Shrinks(AfterRun);

    public bool AfterNothing
    {
        get => AfterRun == CleanupAfterRun.Nothing;
        set => Pick(value, CleanupAfterRun.Nothing);
    }

    public bool AfterRebuild
    {
        get => AfterRun == CleanupAfterRun.RebuildIndexes;
        set => Pick(value, CleanupAfterRun.RebuildIndexes);
    }

    public bool AfterShrinkThenRebuild
    {
        get => AfterRun == CleanupAfterRun.ShrinkThenRebuild;
        set => Pick(value, CleanupAfterRun.ShrinkThenRebuild);
    }

    public bool AfterShrinkRebuildShrink
    {
        get => AfterRun == CleanupAfterRun.ShrinkRebuildShrink;
        set => Pick(value, CleanupAfterRun.ShrinkRebuildShrink);
    }

    public bool BrokerLeave
    {
        get => Broker == CleanupBrokerChoice.Leave;
        set => Pick(value, CleanupBrokerChoice.Leave);
    }

    public bool BrokerCloseDead
    {
        get => Broker == CleanupBrokerChoice.CloseDeadConversations;
        set => Pick(value, CleanupBrokerChoice.CloseDeadConversations);
    }

    public bool BrokerReset
    {
        get => Broker == CleanupBrokerChoice.Reset;
        set => Pick(value, CleanupBrokerChoice.Reset);
    }

    public CleanupOptionsChoice Choice(bool runStepsNow)
    {
        return new CleanupOptionsChoice(EmptyJournals, EmptyProcessState, CollectOrphans, AfterRun, Broker, runStepsNow);
    }

    public async Task LoadBrokerStateAsync(Func<Task<CleanupBrokerState?>> read)
    {
        try
        {
            var state = await read();
            BrokerStateText = state is null ? "the database is not known yet, so Service Broker could not be read" : Describe(state);
        }
        catch (Exception ex)
        {
            BrokerStateText = "Service Broker could not be read: " + ex.Message;
        }
    }

    public static string Describe(CleanupBrokerState state)
    {
        var footprint = state.Footprint;
        string tables = string.Join(", ", footprint.Tables.Select(table => $"{table.Name} {table.Megabytes:N0} MB"));
        string head = $"Service Broker is {(footprint.Enabled ? "enabled" : "disabled")}, its conversation tables take {footprint.ConversationTablesMb:N0} MB ({tables})";
        if (state.Conversations is null)
        {
            return $"{head}. The conversations could not be counted: {state.CountFailure}";
        }

        if (state.Conversations.Count == 0)
        {
            return $"{head}. There are no conversations";
        }

        long dead = state.Conversations.Where(count => count.Dead).Sum(count => count.Count);
        long live = state.Conversations.Where(count => count.Live).Sum(count => count.Count);
        string byState = string.Join(", ", state.Conversations.Select(count => $"{count.State} {count.Count:N0}"));
        return $"{head}. Conversations by state: {byState}. Of them {dead:N0} dead, which closing frees, and {live:N0} live";
    }

    private void Pick(bool value, CleanupAfterRun choice)
    {
        if (value)
        {
            AfterRun = choice;
        }
    }

    private void Pick(bool value, CleanupBrokerChoice choice)
    {
        if (value)
        {
            Broker = choice;
        }
    }
}
