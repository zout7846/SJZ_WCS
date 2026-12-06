namespace Interface.Scheduling
{
    /// <summary>四组拆垛业务的后台入口与人工干预入口。</summary>
    public interface ITaskSchedulingService
    {
        Task RunAsync(int intervalMs, CancellationToken token);
        Task<bool> PauseAsync(long taskId);
        Task<bool> ResumeAsync(long taskId);
        Task<bool> ResolveAsync(long taskId, bool accepted);
    }
}
