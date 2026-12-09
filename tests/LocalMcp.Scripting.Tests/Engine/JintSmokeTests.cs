using Jint;

namespace LocalMcp.Scripting.Tests.Engine;

/// <summary>Wave 0 smoke test: the pinned Jint version loads and evaluates. WP 2E adds the real tests.</summary>
public sealed class JintSmokeTests
{
    [Fact]
    public void Jint_evaluates_modern_javascript()
    {
        var engine = new Jint.Engine(o => o.TimeoutInterval(TimeSpan.FromSeconds(5)));
        var result = engine.Evaluate("const xs = [1, 2, 3]; xs.map(x => x * 2).reduce((a, b) => a + b, 0)");
        Assert.Equal(12, result.AsNumber());
    }
}
