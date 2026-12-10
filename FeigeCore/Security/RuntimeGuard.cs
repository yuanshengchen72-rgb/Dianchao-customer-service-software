using System.Diagnostics;
using FeigeCore.Licensing;

namespace FeigeCore.Security;

/// <summary>
/// 温和型运行时与授权完整性守卫（仅使用标准托管检测，不调用敏感底层内核钩子，避免杀毒软件误报）。
/// </summary>
public static class RuntimeGuard
{
    public static bool IsCleanRuntime()
    {
#if DEBUG
        return true;
#else
        return !Debugger.IsAttached && !Debugger.IsLogging();
#endif
    }

    /// <summary>独立复核当前本机是否存在有效在线授权会话或处于合法 72 小时离线宽限期内（防止单点跳过登录框）。</summary>
    public static bool HasValidLicenseState(LicenseSession? activeSession, LicenseStore store, DateTimeOffset now)
    {
        if (!IsCleanRuntime()) return false;
        if (activeSession is { AccessToken.Length: > 10, AccountId.Length: > 0 })
            return true;

        var stored = store.Load();
        if (stored == null || string.IsNullOrWhiteSpace(stored.RefreshToken) || string.IsNullOrWhiteSpace(stored.Login))
            return false;

        return LicenseGate.Decide(LicenseFailure.Offline, stored.LastVerified, now) == LicenseDecision.Allow;
    }
}
