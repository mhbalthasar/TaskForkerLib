// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

using TaskForkerLib.Abstractions;
using TaskForkerLib.Configuration;
using TaskForkerLib.Guardian;
using TaskForkerLib.Launcher;
using TaskForkerLib.Protocol;
using TaskForkerLib.Remoting;
using TaskForkerLib.Transport;

namespace TaskForkerLib;

public static class TaskForker
{
    public static TaskForkerServerBuilder CreateServer()
    {
        return new TaskForkerServerBuilder();
    }

    public static TaskForkerClientBuilder CreateClient()
    {
        return new TaskForkerClientBuilder();
    }

    public static LauncherHost CreateLauncher(string? configPath = null)
    {
        if (configPath != null)
            return new LauncherHost(GuardConfig.Load(configPath));
        return new LauncherHost();
    }

    public static LauncherHost CreateLauncher(GuardConfig config)
    {
        return new LauncherHost(config);
    }
}

public class TaskForkerServerBuilder
{
    private ITransport? _transport;
    private bool _autoTransportRequested;
    private GuardConfig? _config;
    private readonly RemoteObjectManager _objectManager = new();
    private FastSerializer? _serializer;
    private string? _endpoint;

    public TaskForkerServerBuilder UseTransport(ITransport transport)
    {
        _transport = transport;
        _autoTransportRequested = false;
        return this;
    }

    public TaskForkerServerBuilder UseTransport(TransportType type)
    {
        if (type == TransportType.Auto)
        {
            _transport = null;
            _autoTransportRequested = true;
            return this;
        }

        var factory = TransportFactory.CreateDefault();
        _transport = factory.Create(type);
        _autoTransportRequested = false;
        return this;
    }

    public TaskForkerServerBuilder LoadConfig(string path)
    {
        _config = GuardConfig.Load(path);
        return this;
    }

    public TaskForkerServerBuilder LoadConfig(GuardConfig config)
    {
        _config = config;
        return this;
    }

    public TaskForkerServerBuilder UseEndpoint(string endpoint)
    {
        _endpoint = endpoint;
        return this;
    }

    public TaskForkerServerBuilder WithSerializer(FastSerializer serializer)
    {
        _serializer = serializer;
        return this;
    }

    public TaskForkerServerBuilder RegisterService<T>(string name, T instance) where T : class
    {
        _objectManager.RegisterService(name, instance);
        return this;
    }

    public ServerGuardian Build()
    {
        _config ??= ConfigLoader.LoadOrDefault();
        if (_transport == null)
        {
            var factory = TransportFactory.CreateDefault();
            var transportStr = _autoTransportRequested
                ? nameof(TransportType.Auto)
                : _config.Server.Transport;
            _transport = string.Equals(transportStr, "auto", StringComparison.OrdinalIgnoreCase)
                ? factory.CreateAuto(new TransportSelectionOptions
                {
                    RequireMultiClient = _config.Server.MaxClients > 1,
                })
                : factory.Create(transportStr);
        }

        var guardian = new ServerGuardian(_transport, _objectManager, _serializer, _config);
        if (!string.IsNullOrWhiteSpace(_endpoint))
            guardian.Endpoint = _endpoint;
        return guardian;
    }
}

public class TaskForkerClientBuilder
{
    private ITransport? _transport;
    private bool _autoTransportRequested;
    private GuardConfig? _config;
    private readonly RemoteObjectManager _objectManager = new();
    private FastSerializer? _serializer;

    public TaskForkerClientBuilder UseTransport(ITransport transport)
    {
        _transport = transport;
        _autoTransportRequested = false;
        return this;
    }

    public TaskForkerClientBuilder UseTransport(TransportType type)
    {
        if (type == TransportType.Auto)
        {
            _transport = null;
            _autoTransportRequested = true;
            return this;
        }

        var factory = TransportFactory.CreateDefault();
        _transport = factory.Create(type);
        _autoTransportRequested = false;
        return this;
    }

    public TaskForkerClientBuilder LoadConfig(string path)
    {
        _config = GuardConfig.Load(path);
        return this;
    }

    public TaskForkerClientBuilder LoadConfig(GuardConfig config)
    {
        _config = config;
        return this;
    }

    public TaskForkerClientBuilder WithSerializer(FastSerializer serializer)
    {
        _serializer = serializer;
        return this;
    }

    public ClientGuardian Build()
    {
        _config ??= ConfigLoader.LoadOrDefault();
        if (_transport == null)
        {
            var factory = TransportFactory.CreateDefault();
            var transportStr = _autoTransportRequested
                ? nameof(TransportType.Auto)
                : _config.Client.Transport;
            _transport = string.Equals(transportStr, "auto", StringComparison.OrdinalIgnoreCase)
                ? factory.CreateAuto()
                : factory.Create(transportStr);
        }

        return new ClientGuardian(_transport, _objectManager, _serializer, _config);
    }
}
