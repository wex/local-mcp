namespace LocalMcp.App.Composition;

/// <summary>
/// A step of the app's start (PLAN 7j). The steps registered in DI run on the UI thread, in
/// <see cref="Order"/>, after the host is built and before it starts, so before any listener
/// accepts a client. A step may show a dialog. The first one that returns false ends the app
/// without starting the host.
/// </summary>
/// <remarks>
/// Register one with <c>services.AddSingleton&lt;IStartupStep, MyStep&gt;()</c> in a feature's
/// <see cref="IFeatureModule.ConfigureServices"/> or in an <c>IServiceModule</c>. Orders in use:
/// 100 the project folder's checks (writable, lock, versions), 200 the first-use dialog.
/// </remarks>
public interface IStartupStep
{
    int Order { get; }

    /// <summary>Runs the step. False ends the app; the step has already told the user why.</summary>
    Task<bool> RunAsync(CancellationToken cancellationToken);
}
