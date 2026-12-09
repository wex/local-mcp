using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Modules;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// Module loader that refuses every <c>import(...)</c> with a TypeError the script can see,
/// instead of Jint's default, which fails the whole run with a CLR exception.
/// </summary>
internal sealed class NoModuleLoader : IModuleLoader
{
    private readonly Jint.Engine _engine;

    public NoModuleLoader(Jint.Engine engine)
    {
        _engine = engine;
    }

    public ResolvedSpecifier Resolve(string? referencingModuleLocation, ModuleRequest moduleRequest) => throw Refused();

    public Module LoadModule(Jint.Engine engine, ResolvedSpecifier resolved) => throw Refused();

    private JavaScriptException Refused() =>
        new(_engine.Intrinsics.TypeError.Construct(
            [new JsString("Scripts cannot import modules; only the host API (open, workspace, args, output, console) is available.")],
            _engine.Intrinsics.TypeError));
}
