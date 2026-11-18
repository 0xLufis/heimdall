namespace App.Agent.Daemon.CommandHandling;

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using App.Agent.Daemon.Infrastructure.Plugins;
using App.Agent.Daemon.Interfaces;
using App.Contracts.Enums;
using App.Contracts.Errors;
using App.Contracts.Plugins;
using App.Shared.Protos;
using App.Contracts.Sanitization;
using Microsoft.Extensions.Logging;

/// <summary>
/// Verifies, sanitizes, and executes incoming server commands directed to the edge daemon.
/// Enforces digital signature verification, role-based command execution policies,
/// cross-platform path validation, and plugin lifecycle execution sandboxing.
/// </summary>
public class CommandHandler : ICommandHandler
{
    private readonly IConfigurationService _configService;
    private readonly IFileSystemScanner _fileScanner;
    private readonly IPluginManager? _pluginManager;
    private readonly IPluginHost? _pluginHost;
    private readonly ISystemInfoReporter? _reporter;
    private readonly ILogger<CommandHandler> _logger;
    private readonly ICommandAuthenticator _authenticator;
    private readonly App.Contracts.Configuration.AgentFeatureFlags _featureFlags;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandHandler"/> class.
    /// Merges explicitly provided feature flags with environment variable overrides
    /// to guarantee strict security defaults and runtime compatibility across environments.
    /// </summary>
    /// <param name="configService">Service providing daemon configuration and signature verification.</param>
    /// <param name="fileScanner">Scanner for verifying file system operations.</param>
    /// <param name="logger">Diagnostic logger instance.</param>
    /// <param name="pluginManager">Optional manager for plugin lifecycle management.</param>
    /// <param name="reporter">Optional reporter for diagnostic telemetry synchronizations.</param>
    /// <param name="featureFlags">Optional feature flag set; defaults to environment-derived flags.</param>
    /// <param name="authenticator">Command authentication; defaults to a <see cref="CommandAuthenticator"/>
    /// without machine identity (envelope commands are then rejected), so production registers one.</param>
    public CommandHandler(
        IConfigurationService configService,
        IFileSystemScanner fileScanner,
        ILogger<CommandHandler> logger,
        IPluginManager? pluginManager = null,
        ISystemInfoReporter? reporter = null,
        App.Contracts.Configuration.AgentFeatureFlags? featureFlags = null,
        ICommandAuthenticator? authenticator = null,
        IPluginHost? pluginHost = null)
    {
        _authenticator = authenticator ?? new CommandAuthenticator(configService ?? throw new ArgumentNullException(nameof(configService)));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileScanner = fileScanner ?? throw new ArgumentNullException(nameof(fileScanner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pluginManager = pluginManager;
        _pluginHost = pluginHost;
        _reporter = reporter;

        // Merge provided flags with environment defaults to ensure compatibility
        var envFlags = App.Contracts.Configuration.AgentFeatureFlags.FromEnvironment();
        _featureFlags = featureFlags != null 
            ? new App.Contracts.Configuration.AgentFeatureFlags
              {
                  EnableDebugFeatures = featureFlags.EnableDebugFeatures || envFlags.EnableDebugFeatures,
                  EnableDevFeatures = featureFlags.EnableDevFeatures || envFlags.EnableDevFeatures
              }
            : envFlags;
    }

    public async Task<CommandExecutionResult> HandleCommandAsync(ServerCommand command)
    {
        if (command == null)
        {
            return new CommandExecutionResult(false, "Command cannot be null", ErrorCode.InvalidInput);
        }

        _logger.LogInformation("Processing command: Type={Type}", command.Type);

        // 1. Authentication: signature over the envelope (type, target, payload, validity, nonce)
        var authentication = _authenticator.Authenticate(command);
        if (!authentication.Accepted)
        {
            return new CommandExecutionResult(false, $"Signature verification failed: {authentication.Reason}", ErrorCode.SignatureVerificationFailed);
        }

        // 2. Strongly-Typed Command Dispatch via Enum Pattern Matching
        if (!TryParseCommandType(command.Type, out var commandType))
        {
            _logger.LogWarning("Unknown command type received: {Type}", command.Type);
            return new CommandExecutionResult(false, $"Unknown command type '{command.Type}'", ErrorCode.InvalidInput);
        }

        return commandType switch
        {
            AgentCommandType.UpdateConfig or AgentCommandType.SetMasterPolicy => HandleConfigUpdate(command),
            AgentCommandType.FileCheck => await HandleFileCheckAsync(command),
            AgentCommandType.ExecuteDiagnostic => HandleDiagnosticRoutineOrShellExec(command),
            AgentCommandType.InstallPlugin => await HandleInstallPluginAsync(command),
            AgentCommandType.UninstallPlugin => await HandleUninstallPluginAsync(command),
            AgentCommandType.ExecutePlugin => await HandleExecutePluginAsync(command),
            AgentCommandType.TriggerDiagnosticSnapshot => await HandleDiagnosticSnapshotAsync(command),
            AgentCommandType.PluginControl => await HandlePluginControlAsync(command),
            _ => new CommandExecutionResult(false, $"Unsupported command type '{command.Type}'", ErrorCode.InvalidInput)
        };
    }

    private static bool TryParseCommandType(string? typeStr, out AgentCommandType commandType)
    {
        commandType = default;
        if (string.IsNullOrWhiteSpace(typeStr)) return false;

        var normalized = typeStr.Trim().ToUpperInvariant();
        return normalized switch
        {
            "UPDATE_CONFIG" => Set(AgentCommandType.UpdateConfig, out commandType),
            "SET_MASTER_POLICY" => Set(AgentCommandType.SetMasterPolicy, out commandType),
            "FILE_CHECK" => Set(AgentCommandType.FileCheck, out commandType),
            "EXECUTE_DIAGNOSTIC" => Set(AgentCommandType.ExecuteDiagnostic, out commandType),
            "SHELL_EXEC" => Set(AgentCommandType.ExecuteDiagnostic, out commandType),
            "DIAGNOSTIC_DUMP" => Set(AgentCommandType.ExecuteDiagnostic, out commandType),
            "INSTALL_PLUGIN" => Set(AgentCommandType.InstallPlugin, out commandType),
            "UNINSTALL_PLUGIN" => Set(AgentCommandType.UninstallPlugin, out commandType),
            "EXECUTE_PLUGIN" => Set(AgentCommandType.ExecutePlugin, out commandType),
            "TRIGGER_DIAGNOSTIC_SNAPSHOT" => Set(AgentCommandType.TriggerDiagnosticSnapshot, out commandType),
            "PLUGIN_CONTROL" => Set(AgentCommandType.PluginControl, out commandType),
            _ => Enum.TryParse<AgentCommandType>(typeStr, true, out commandType)
        };

        static bool Set(AgentCommandType type, out AgentCommandType target)
        {
            target = type;
            return true;
        }
    }

    private CommandExecutionResult HandleDiagnosticRoutineOrShellExec(ServerCommand command)
    {
        // Verbose diagnostic dumps are a debug feature: dev builds only (HEIMDALL_DEV), and there only with
        // EnableDebugFeatures (HEIMDALL_ENABLE_DEBUG). A release build rejects every dump request.
        bool isDumpRequest = string.Equals(command.Type, "DIAGNOSTIC_DUMP", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(command.Payload) && command.Payload.Contains("dump", StringComparison.OrdinalIgnoreCase));
#if HEIMDALL_DEV
        bool dumpsAllowed = _featureFlags.EnableDebugFeatures;
#else
        const bool dumpsAllowed = false;
#endif

        if (isDumpRequest && !dumpsAllowed)
        {
            _logger.LogWarning("Diagnostic dump routine rejected: verbose diagnostic dumps are disabled (debug features off, or a release build without them).");
            return new CommandExecutionResult(false, "Verbose diagnostic dumps are disabled", ErrorCode.RemoteExecutionDisabled);
        }

        return HandleShellExec(command);
    }

    private async Task<CommandExecutionResult> HandleDiagnosticSnapshotAsync(ServerCommand command)
    {
        _logger.LogInformation("Processing on-demand TRIGGER_DIAGNOSTIC_SNAPSHOT command: {Payload}", command.Payload);

        if (_reporter != null)
        {
            try
            {
                // Trigger an immediate on-demand telemetry sync pass to capture live endpoint hardware/OT state
                await _reporter.TriggerSyncAsync();
                return new CommandExecutionResult(true, "Triggered on-demand telemetry synchronization for diagnostic snapshot", ErrorCode.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to execute immediate telemetry synchronization for diagnostic snapshot");
                return new CommandExecutionResult(false, $"Failed to synchronize telemetry: {ex.Message}", ErrorCode.InternalError);
            }
        }

        return new CommandExecutionResult(true, "Acknowledged diagnostic snapshot request (no reporter attached)", ErrorCode.None);
    }

    private CommandExecutionResult HandleConfigUpdate(ServerCommand command)
    {
        // Already authenticated above; verifying the payload signature again would reject envelope-signed commands.
        bool updated = _configService.ApplyAuthenticatedConfigUpdate(command.Payload, out var problem);
        if (updated)
        {
            return new CommandExecutionResult(true, "Configuration updated successfully", ErrorCode.None);
        }

        return new CommandExecutionResult(false, $"Configuration update rejected: {problem ?? "invalid configuration"}", ErrorCode.InvalidPayload);
    }

    private Task<CommandExecutionResult> HandleFileCheckAsync(ServerCommand command)
    {
        if (!_configService.Config.AllowRemoteExecution)
        {
            _logger.LogWarning("FILE_CHECK command rejected: remote execution disabled by policy.");
            return Task.FromResult(new CommandExecutionResult(false, "Remote execution is disabled by policy", ErrorCode.RemoteExecutionDisabled));
        }

        // Cross-platform path validation: PathSanitizer normalizes directory separators ('/' and '\'),
        // prevents directory traversal (../), strips control/null characters, and enforces executable extension
        // restrictions across both Windows and POSIX operating systems without OS-specific leakage.
        if (!PathSanitizer.TrySanitizePath(command.Payload, out var safePath, out var errorCode, disallowExecutables: true))
        {
            _logger.LogWarning("FILE_CHECK command rejected: path '{RawPath}' failed sanitization (Code: {Code})", command.Payload, errorCode);
            return Task.FromResult(new CommandExecutionResult(false, $"Path validation failed: {errorCode}", errorCode));
        }

        if (!File.Exists(safePath) && !Directory.Exists(safePath))
        {
            return Task.FromResult(new CommandExecutionResult(false, $"Target path not found: {safePath}", ErrorCode.EntityNotFound));
        }

        _logger.LogInformation("FILE_CHECK executed safely on validated path: {SafePath}", safePath);
        return Task.FromResult(new CommandExecutionResult(true, $"File check passed for {safePath}", ErrorCode.None));
    }

    private CommandExecutionResult HandleShellExec(ServerCommand command)
    {
        if (!_configService.Config.AllowRemoteExecution)
        {
            _logger.LogWarning("SHELL_EXEC command rejected: remote execution disabled by policy.");
            return new CommandExecutionResult(false, "Remote execution is disabled by policy", ErrorCode.RemoteExecutionDisabled);
        }

        if (!CommandSanitizer.IsSafeCommandString(command.Payload, out var errorCode))
        {
            _logger.LogWarning("SHELL_EXEC command rejected: payload contains forbidden characters or patterns (Code: {Code})", errorCode);
            return new CommandExecutionResult(false, $"Command validation failed: {errorCode}", errorCode);
        }

        // There is no diagnostic runner: say so instead of reporting a run that did not happen.
        _logger.LogWarning("{Type} command not executed: remote diagnostic execution is not implemented by this agent.", command.Type);
        return new CommandExecutionResult(false, "Remote diagnostic execution is not implemented by this agent; nothing was run", ErrorCode.InvalidInput);
    }

    private async Task<CommandExecutionResult> HandleInstallPluginAsync(ServerCommand command)
    {
        if (_pluginManager == null)
        {
            return new CommandExecutionResult(false, "PluginManager is not available on agent", ErrorCode.InternalError);
        }

        try
        {
            var bundle = JsonSerializer.Deserialize<PluginPackageBundle>(command.Payload);
            if (bundle == null || bundle.Manifest == null)
            {
                return new CommandExecutionResult(false, "Invalid plugin bundle payload", ErrorCode.InvalidPayload);
            }

            var result = await _pluginManager.InstallPluginAsync(bundle);
            return new CommandExecutionResult(result.Success, result.Message ?? "Plugin install completed", result.ErrorCode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deserialize and install plugin");
            return new CommandExecutionResult(false, ex.Message, ErrorCode.InvalidPayload);
        }
    }

    private async Task<CommandExecutionResult> HandleUninstallPluginAsync(ServerCommand command)
    {
        if (_pluginManager == null)
        {
            return new CommandExecutionResult(false, "PluginManager is not available on agent", ErrorCode.InternalError);
        }

        // The id names the plugin's directories: only a plugin id is looked up (".." used to resolve to the install directory).
        if (PluginIds.Canonicalize(command.Payload) is not { } pluginId) return InvalidPluginId(command.Payload);
        bool removed = await _pluginManager.UninstallPluginAsync(pluginId);
        return new CommandExecutionResult(
            removed,
            removed ? $"Plugin '{pluginId}' uninstalled." : $"Plugin '{pluginId}' not found.",
            removed ? ErrorCode.None : ErrorCode.PluginNotFound);
    }

    private async Task<CommandExecutionResult> HandleExecutePluginAsync(ServerCommand command)
    {
        if (_pluginManager == null)
        {
            return new CommandExecutionResult(false, "PluginManager is not available on agent", ErrorCode.InternalError);
        }

        if (PluginIds.Canonicalize(command.Payload) is not { } pluginId) return InvalidPluginId(command.Payload);
        var execResult = await _pluginManager.ExecutePluginAsync(pluginId);
        return new CommandExecutionResult(
            execResult.Success,
            string.IsNullOrWhiteSpace(execResult.StandardOutput) ? execResult.StandardError : execResult.StandardOutput,
            execResult.ErrorCode);
    }

    private static CommandExecutionResult InvalidPluginId(string? pluginId) =>
        new(false, PluginIds.Problem(pluginId?.Trim().ToLowerInvariant()) ?? $"'{PluginIds.Shown(pluginId)}' is not a plugin id.", ErrorCode.InvalidInput);

    /// <summary>
    /// PLUGIN_CONTROL (<see cref="PluginControlRequest"/>): start / stop / restart a service plugin, roll a plugin
    /// back to its previous version, change its settings (enabled, configuration) or invoke a plugin action.
    /// The result message carries the plugin's status (no secrets: configuration values are never echoed).
    /// </summary>
    private async Task<CommandExecutionResult> HandlePluginControlAsync(ServerCommand command)
    {
        if (_pluginManager == null || _pluginHost == null)
        {
            return new CommandExecutionResult(false, "Plugin host is not available on agent", ErrorCode.InternalError);
        }

        PluginControlRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<PluginControlRequest>(command.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException ex)
        {
            return new CommandExecutionResult(false, $"Invalid PLUGIN_CONTROL payload: {ex.Message}", ErrorCode.InvalidPayload);
        }
        if (request == null || string.IsNullOrWhiteSpace(request.PluginId) || string.IsNullOrWhiteSpace(request.Operation))
        {
            return new CommandExecutionResult(false, "PLUGIN_CONTROL needs pluginId and operation.", ErrorCode.InvalidPayload);
        }

        if (PluginIds.Canonicalize(request.PluginId) is not { } pluginId) return InvalidPluginId(request.PluginId);
        string operation = request.Operation.Trim().ToLowerInvariant();
        _logger.LogInformation("PLUGIN_CONTROL {Operation} for plugin '{PluginId}'.", operation, pluginId);

        PluginOperationResult result;
        switch (operation)
        {
            case PluginControlOperations.Start:
                result = await _pluginHost.StartAsync(pluginId);
                break;
            case PluginControlOperations.Stop:
                result = await _pluginHost.StopAsync(pluginId);
                break;
            case PluginControlOperations.Restart:
                result = await _pluginHost.RestartAsync(pluginId);
                break;
            case PluginControlOperations.Rollback:
                var rollback = await _pluginManager.RollbackAsync(pluginId);
                result = new PluginOperationResult(rollback.Success, rollback.Message ?? string.Empty, _pluginHost.GetStatus(pluginId), rollback.ErrorCode);
                break;
            case PluginControlOperations.Configure:
                result = await _pluginManager.ConfigureAsync(pluginId, request.Enabled, request.Configuration);
                if (result.Success) await _pluginHost.ReconcileAsync();
                result = result with { Status = _pluginHost.GetStatus(pluginId) };
                break;
            case PluginControlOperations.Action:
                if (string.IsNullOrWhiteSpace(request.ActionName))
                    return new CommandExecutionResult(false, "PLUGIN_CONTROL action needs actionName.", ErrorCode.InvalidPayload);
                result = await _pluginHost.InvokeActionAsync(pluginId, request.ActionName.Trim(), request.Arguments);
                break;
            default:
                return new CommandExecutionResult(false, $"Unknown PLUGIN_CONTROL operation '{request.Operation}'.", ErrorCode.InvalidInput);
        }

        string message = result.Message;
        if (result.Status != null)
        {
            message += " Status: " + JsonSerializer.Serialize(result.Status, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
        }
        return new CommandExecutionResult(result.Success, message, result.ErrorCode);
    }
}
