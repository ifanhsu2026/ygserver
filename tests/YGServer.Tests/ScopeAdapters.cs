using YGServer.Projects;

namespace YGServer.Tests;

/// <summary>
/// 测试用的项目作用域：只做「用户自己的库 + 项目存在性」判定，
/// 够单元测试用；共享项目的成员资格由 Host 层的 ProjectAccess 负责。
/// </summary>
public sealed class UserScope(Func<string, ProjectService> forUser) : IProjectScope
{
    public ProjectService? Resolve(string userId, string projectId)
    {
        var svc = forUser(userId);
        if (string.IsNullOrWhiteSpace(projectId)) return svc;
        return svc.Find(projectId) == null ? null : svc;
    }

    public IReadOnlyList<(ProjectService Service, Project Project)> ListVisible(string userId)
    {
        var svc = forUser(userId);
        return svc.ListProjects().Select(p => (svc, p)).ToList();
    }
}
