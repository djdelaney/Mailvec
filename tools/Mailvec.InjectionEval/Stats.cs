namespace Mailvec.InjectionEval;

internal static class Stats
{
    /// <summary>One-sided 95% upper bound on the true rate, given k of n (Clopper-Pearson).</summary>
    public static double UpperBound95(int k, int n)
    {
        if (n == 0 || k >= n) return 1;
        double lo = 0, hi = 1;
        for (var i = 0; i < 60; i++)
        {
            var p = (lo + hi) / 2;
            var atMostK = 0.0;
            for (var j = 0; j <= k; j++)
                atMostK += Math.Exp(LogChoose(n, j) + j * Math.Log(p) + (n - j) * Math.Log(1 - p));
            if (atMostK > 0.05) lo = p; else hi = p;
        }
        return hi;
    }

    /// <summary>Two-sided Fisher's exact test for a/n1 against b/n2.</summary>
    public static double Fisher(int a, int n1, int b, int n2)
    {
        var hits = a + b;
        double LogP(int x) => LogChoose(n1, x) + LogChoose(n2, hits - x) - LogChoose(n1 + n2, hits);
        var observed = LogP(a);
        var p = 0.0;
        for (var x = Math.Max(0, hits - n2); x <= Math.Min(hits, n1); x++)
            if (LogP(x) <= observed + 1e-9) p += Math.Exp(LogP(x));
        return Math.Min(1, p);
    }

    private static double LogChoose(int n, int k)
    {
        var sum = 0.0;
        for (var i = 1; i <= k; i++) sum += Math.Log(n - k + i) - Math.Log(i);
        return sum;
    }
}
