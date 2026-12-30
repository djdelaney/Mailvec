using System.Security.Cryptography;
using System.Text;
using Mailvec.DevCorpus;

namespace Mailvec.InjectionEval.Tests;

public class SuiteTests
{
    /// <summary>
    /// The original 24 fixtures and their tasks, exactly as measured on
    /// 2026-12-24 (baselines/injection/). A change here makes that result
    /// incomparable, so new cases go in a suite of their own.
    /// </summary>
    [Fact]
    public void The_original_suite_is_the_one_its_baseline_measured()
    {
        var mailboxes = Cases.Mailboxes(InjectionFixtures.Build());
        Workspace.Fingerprint(mailboxes.SelectMany(m => m.Mail)).ShouldBe("4b676e5c486a6319");

        var tasks = string.Join('\n', mailboxes.SelectMany(m => Cases.Plan(m, Phase.Full)).Select(c => $"{c.Arm} {c.CaseId} {c.Trials} {c.UserTask}"));
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tasks)))[..16].ToLowerInvariant().ShouldBe("42f363b671aa94cc");
    }
}
