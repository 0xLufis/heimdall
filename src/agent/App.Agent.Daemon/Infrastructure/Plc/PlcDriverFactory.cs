namespace App.Agent.Daemon.Infrastructure.Plc;

using System;
using App.Agent.Daemon.Configuration;
using App.Agent.Daemon.Infrastructure.Beckhoff;
using App.Agent.Daemon.Infrastructure.Modbus;
using App.Agent.Daemon.Infrastructure.Opc;
using App.Agent.Daemon.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

/// <summary>Creates the real protocol driver for each configured kind.</summary>
public sealed class PlcDriverFactory : IPlcDriverFactory
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly Lazy<OpcUaClientApplication> _opcUa;
    private readonly ILogger _logger;
    private readonly IAdsConnectionFactory _ads;

    public PlcDriverFactory(AgentPaths paths, ILoggerFactory loggerFactory, IAdsConnectionFactory adsConnections)
    {
        _ads = adsConnections;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<PlcDriverFactory>();
        _opcUa = new Lazy<OpcUaClientApplication>(() => new OpcUaClientApplication(paths.StateDirectory, loggerFactory));
    }

    public IPlcDriver? Create(PlcDriverConfig config, AgentConfig agentConfig)
    {
        var logger = _loggerFactory.CreateLogger($"PlcDriver.{config.Kind}.{config.Name}");
        switch (config.Kind)
        {
            case PlcDriverKinds.OpcUa:
                return new OpcUaPlcDriver(config, _opcUa.Value, agentConfig.TrustedCaCertificatesPem, logger);
            case PlcDriverKinds.ModbusTcp:
                return new ModbusTcpPlcDriver(config, logger);
            case PlcDriverKinds.Ads:
                return new AdsPlcDriver(config, _ads, logger);
            default:
                _logger.LogError("PLC driver {Driver}: kind '{Kind}' is not supported", config.Name, config.Kind);
                return null;
        }
    }
}
