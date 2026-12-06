using Model.Tasks;

namespace Service.PLC;

/// <summary>管理四期的独立运行状态。关闭完成后，该期才允许开启下一轮连接。</summary>
public sealed class PhaseOperations
{
    public static IReadOnlyList<TaskGroup> Groups { get; } = Array.AsReadOnly(Enum.GetValues<TaskGroup>());

    private sealed class Phase
    {
        public bool Enabled;
        public CancellationTokenSource? Session;
        public TaskCompletionSource Changed = NewSignal();
    }

    private readonly Dictionary<TaskGroup, Phase> _phases = Groups.ToDictionary(group => group, _ => new Phase());

    public (bool Enabled, bool Stopping) GetState(TaskGroup group)
    {
        Phase phase = _phases[group];
        lock (phase)
            return (phase.Enabled, phase.Session?.IsCancellationRequested == true);
    }

    public void SetEnabled(TaskGroup group, bool enabled)
    {
        Phase phase = _phases[group];
        lock (phase)
        {
            if (phase.Enabled == enabled) return;
            phase.Enabled = enabled;
            if (!enabled) phase.Session?.Cancel();
            phase.Changed.TrySetResult();
            phase.Changed = NewSignal();
        }
    }

    /// <summary>同一期的两次运行串行进行，包含上一次关闭连接的时间。</summary>
    public async Task RunAsync(TaskGroup group, Func<CancellationToken, Task> run, CancellationToken stoppingToken)
    {
        Phase phase = _phases[group];
        while (!stoppingToken.IsCancellationRequested)
        {
            CancellationTokenSource? session;
            Task changed;
            lock (phase)
            {
                changed = phase.Changed.Task;
                session = phase.Enabled ? CancellationTokenSource.CreateLinkedTokenSource(stoppingToken) : null;
                phase.Session = session;
            }

            if (session == null)
            {
                await changed.WaitAsync(stoppingToken);
                continue;
            }

            try { await run(session.Token); }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
            finally
            {
                lock (phase)
                {
                    if (!session.IsCancellationRequested) phase.Enabled = false;
                    phase.Session = null;
                    session.Dispose();
                }
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
