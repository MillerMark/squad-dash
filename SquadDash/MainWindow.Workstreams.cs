namespace SquadDash;

public partial class MainWindow
{
    private void InitializeWorkstreamUi()
    {
        _promptQueueCoordinator.QueuedIndicatorsChanged += RefreshQueuedWorkstreamIndicators;
        _promptQueueCoordinator.RunningWorkstreamChanged += RefreshQueuedWorkstreamIndicators;
        _promptQueueCoordinator.LastRunWorkstreamChanged += RefreshQueuedWorkstreamIndicators;
    }
}
