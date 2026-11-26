namespace Meminerva.Benchmark;

/// <summary>
/// One token rule for every strategy.
/// <para>
/// The estimate is deliberately crude and deliberately shared: the same estimator applied to both
/// sides keeps the comparison honest, and it works with no endpoint configured. When a real
/// endpoint answers, the provider's reported <c>usage</c> replaces this for the answer call - the
/// estimate then only sizes the context, where no usage is available.
/// </para>
/// </summary>
public static class Tokens
{
    public static int Estimate(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (int)Math.Ceiling(text.Length / 4.0);

    public static string Describe(int tokens) =>
        tokens >= 1000 ? $"{tokens / 1000.0:F1}k" : tokens.ToString();
}
