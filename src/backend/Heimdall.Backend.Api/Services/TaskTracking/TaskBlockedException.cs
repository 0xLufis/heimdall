using Heimdall.Shared.Data;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>
/// A task cannot be moved to Done while tasks blocking it are not Done (answered as 409 <c>TaskBlocked</c> with the open
/// blockers, like the ticket closure gate's <c>TicketClosureBlocked</c>).
/// </summary>
public sealed class TaskBlockedException : Exception
{
    public Guid TaskId { get; }
    public string? TaskKey { get; }
    public IReadOnlyList<TaskBoardTaskRef> OpenBlockers { get; }

    public TaskBlockedException(Guid taskId, string? taskKey, IReadOnlyList<TaskBoardTaskRef> openBlockers)
        : base(TaskBoardDependencyRules.DescribeBlocked(taskKey ?? taskId.ToString(), openBlockers))
    {
        TaskId = taskId;
        TaskKey = taskKey;
        OpenBlockers = openBlockers;
    }
}
