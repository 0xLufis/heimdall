using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Heimdall.Backend.Api.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Builds the backend's real host (Program.cs, Development, the PostgreSQL / Redis registrations it makes outside Test)
/// with scope and on-build validation, without starting it: a singleton that takes a scoped service (as
/// StationSourceExpiryService once took the scoped DbContext factory) makes <c>builder.Build()</c> throw, and the
/// backend refuses to start in Development. The other tests' hosts (CustomWebApplicationFactory) replace the database
/// registrations and drop every hosted service, so they cannot see such a registration.
/// Nothing here opens a connection or a socket: the entry point is stopped right after the host is built, before
/// <c>app.Run()</c>, and resolving the hosted services only constructs them.
/// </summary>
public sealed class HostServiceProviderValidationTests
{
    private static readonly string[] Args =
    [
        "--environment=Development",
        // Never contacted (validation does not open connections); an unreachable address in case something tried.
        "--ConnectionStrings:DefaultConnection=Host=127.0.0.1;Port=1;Database=validation_only;Username=none;Password=none",
        "--REDIS_CONNECTION_STRING=127.0.0.1:1,abortConnect=false",
    ];

    [Fact]
    public void RealHost_Builds_WithScopeAndBuildValidation()
    {
        using var host = EntryPointHost.BuildWithoutRunning(typeof(Heimdall.Backend.Api.Program).Assembly, Args);

        // Build() validated every constructor-registered service; reaching here is the assertion.
        Assert.NotNull(host.Services.GetService<IHostEnvironment>());
    }

    [Fact]
    public void RealHost_ConstructsEveryHostedService_FromTheRootProvider()
    {
        // Host.StartAsync resolves the hosted services from the root provider first. With scope validation on, a
        // factory-registered singleton that resolves a scoped service throws here (on-build validation cannot look
        // inside factories).
        using var host = EntryPointHost.BuildWithoutRunning(typeof(Heimdall.Backend.Api.Program).Assembly, Args);

        var hosted = host.Services.GetServices<IHostedService>().ToList();

        Assert.Contains(hosted, h => h is StationSourceExpiryService);
        Assert.True(hosted.Count > 5, $"expected the backend's hosted services, got {hosted.Count}");
    }

    /// <summary>
    /// Runs an application's entry point up to the moment its host is built and stops it there (what
    /// WebApplicationFactory does through HostFactoryResolver, minus the part that lets the entry point go on to
    /// <c>app.Run()</c> and start the hosted services). The host is returned unstarted.
    /// </summary>
    private static class EntryPointHost
    {
        private static readonly AsyncLocal<Capture?> Current = new();

        public static IHost BuildWithoutRunning(Assembly assembly, string[] args)
        {
            var entryPoint = assembly.EntryPoint ?? throw new InvalidOperationException($"{assembly.GetName().Name} has no entry point.");
            var capture = new Capture();
            using var subscription = DiagnosticListener.AllListeners.Subscribe(new AllListenersObserver());
            Current.Value = capture;
            try
            {
                var result = entryPoint.Invoke(null, entryPoint.GetParameters().Length == 0 ? null : new object[] { args });
                if (result is Task task) task.GetAwaiter().GetResult();
            }
            catch (TargetInvocationException ex) when (ex.InnerException is StopEntryPoint)
            {
                // The host was built; the entry point stopped before app.Run().
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                // Show the host's own error (e.g. "Some services are not able to be constructed ...").
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
            finally
            {
                Current.Value = null;
            }

            return capture.Host ?? throw new InvalidOperationException("The entry point returned without building a host.");
        }

        private sealed class Capture
        {
            public IHost? Host;
        }

        private sealed class StopEntryPoint : Exception
        {
            public StopEntryPoint() : base("Host built; the entry point is stopped before it runs the host.") { }
        }

        private sealed class AllListenersObserver : IObserver<DiagnosticListener>
        {
            public void OnNext(DiagnosticListener listener)
            {
                // Hosts built by other tests in parallel write to the same listener name; only this call's
                // (async-local) capture reacts.
                if (listener.Name == "Microsoft.Extensions.Hosting" && Current.Value is not null)
                    listener.Subscribe(new HostingObserver());
            }

            public void OnCompleted() { }
            public void OnError(Exception error) { }
        }

        private sealed class HostingObserver : IObserver<KeyValuePair<string, object?>>
        {
            public void OnNext(KeyValuePair<string, object?> value)
            {
                var capture = Current.Value;
                if (capture is null) return;

                if (value.Key == "HostBuilding" && value.Value is IHostBuilder hostBuilder)
                {
                    // Development turns both on already; explicit so the test does not depend on the environment.
                    hostBuilder.UseDefaultServiceProvider(options =>
                    {
                        options.ValidateScopes = true;
                        options.ValidateOnBuild = true;
                    });
                }
                else if (value.Key == "HostBuilt" && value.Value is IHost host)
                {
                    capture.Host = host;
                    throw new StopEntryPoint();
                }
            }

            public void OnCompleted() { }
            public void OnError(Exception error) { }
        }
    }
}
