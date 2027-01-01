using Runner.Core;
using Runner.Minecraft;
using Runner.Multiplayer;
using Runner.Testing;

namespace Runner.Controller;

internal static class SessionReview
{
    public static CaseOutcome[] Verify(string dir, Assignment task, int exit)
    {
        var plan = task.Plan;
        var cases = plan.Cases;
        List<CaseOutcome> rows = [];
        foreach (string id in cases)
        {
            try
            {
                if (plan.IsServer) ServerRuntime.VerifyCase(dir, plan.Release.Sha256, cases, id);
                else if (plan.Session is "R04" or "R06" or "R07") FaultCases.VerifyCase(dir, task, cases, id);
                else if (plan.IsNetwork) NetworkCases.VerifyCase(dir, task, cases, id);
                else ClientCases.VerifyCase(dir, plan.Release.Sha256, cases, id, plan.RequireBookChecks);
                if (exit != 0 && (id == cases[^1] || !plan.NeedsServer))
                    throw new InvalidDataException("游戏进程未正常退出");
                rows.Add(new(id, "PASS", "逐项证据复核通过", task.RunId, task.Node, task.Attempt));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                rows.Add(new(id, "FAIL", ex.Message, task.RunId, task.Node, task.Attempt));
            }
        }
        return rows.ToArray();
    }
}
