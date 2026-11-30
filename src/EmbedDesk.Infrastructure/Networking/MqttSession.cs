using System.Security.Cryptography.X509Certificates;
using System.Text;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace EmbedDesk.Infrastructure.Networking;

/// <summary>
/// MQTT 3/5 client transport used by the network debugger. The debugger treats
/// the configured topic as both the subscription and publish topic so the
/// regular receive/send panes remain useful for broker loopback tests.
/// </summary>
internal sealed class MqttSession : IMqttTransportSession
{
    private readonly object _gate = new();
    private readonly TransportOptions _options;
    private readonly MqttFactory _factory = new();
    private CancellationTokenSource? _lifetime;
    private Task? _worker;
    private IMqttClient? _client;
    private readonly List<MqttSubscription> _subscriptions;
    private TransportSessionState _state = TransportSessionState.Created;

    public MqttSession(TransportOptions options)
    {
        _options = options;
        var topics = options.MqttSubscribeTopics.Count > 0 ? options.MqttSubscribeTopics : [options.MqttTopic];
        var qos = ValidateQualityOfService(options.MqttQualityOfService);
        _subscriptions = topics.Where(topic => !string.IsNullOrWhiteSpace(topic)).Distinct(StringComparer.Ordinal)
            .Select(topic => new MqttSubscription(topic.Trim(), qos)).ToList();
        Id = Guid.NewGuid().ToString("N");
    }

    public string Id { get; }
    public TransportOptions Options => _options;
    public string? BoundLocalEndpoint { get; private set; }
    public TransportSessionState State { get { lock (_gate) return _state; } }
    public event EventHandler<TransportMessage>? MessageReceived;
    public IReadOnlyList<MqttSubscription> Subscriptions { get { lock (_gate) return _subscriptions.ToArray(); } }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_state is not (TransportSessionState.Created or TransportSessionState.Stopped or TransportSessionState.Faulted)) return Task.CompletedTask;
            _state = TransportSessionState.Starting;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            BoundLocalEndpoint = null;
            _worker = RunAsync(_lifetime.Token);
        }
        Publish(TransportEventKind.StateChanged, null, ReadOnlyMemory<byte>.Empty, null, null);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? lifetime;
        IMqttClient? client;
        lock (_gate)
        {
            if (_state is TransportSessionState.Created or TransportSessionState.Stopped) return;
            _state = TransportSessionState.Stopping;
            lifetime = _lifetime;
            client = _client;
        }
        Publish(TransportEventKind.StateChanged, null, ReadOnlyMemory<byte>.Empty, null, null);
        lifetime?.Cancel();
        if (client?.IsConnected == true)
        {
            try { await client.DisconnectAsync(_factory.CreateClientDisconnectOptionsBuilder().Build(), cancellationToken); }
            catch (Exception) when (lifetime?.IsCancellationRequested == true) { }
        }
        if (_worker is not null)
        {
            try { await _worker.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (lifetime?.IsCancellationRequested == true) { }
        }
        lock (_gate) _client = null;
        lifetime?.Dispose();
        lock (_gate) _lifetime = null;
        SetState(TransportSessionState.Stopped);
    }

    public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var topic = string.IsNullOrWhiteSpace(_options.MqttPublishTopic) ? _options.MqttTopic : _options.MqttPublishTopic;
        return PublishAsync(topic, data, _options.MqttQualityOfService, _options.MqttRetain, cancellationToken);
    }

    public async Task PublishAsync(string topic, ReadOnlyMemory<byte> data, int qualityOfService, bool retain,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentException("topic is required.", nameof(topic));
        if (data.IsEmpty) return;
        var qos = ValidateQualityOfService(qualityOfService);
        IMqttClient? client;
        lock (_gate) client = _client;
        if (client?.IsConnected != true) throw new InvalidOperationException("MQTT 尚未连接到代理服务器。");
        var message = _factory.CreateApplicationMessageBuilder()
            .WithTopic(topic.Trim())
            .WithPayload(data.ToArray())
            .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)qos)
            .WithRetainFlag(retain)
            .Build();
        await client.PublishAsync(message, cancellationToken);
        Publish(TransportEventKind.Sent, topic.Trim(), data, null, null);
    }

    public async Task SubscribeAsync(IReadOnlyList<MqttSubscription> subscriptions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriptions);
        if (subscriptions.Count == 0) return;
        var normalized = subscriptions.Select(item => new MqttSubscription(item.Topic.Trim(),
            ValidateQualityOfService(item.QualityOfService))).ToArray();
        if (normalized.Any(item => item.Topic.Length == 0)) throw new ArgumentException("Subscription topics cannot be empty.");
        IMqttClient? client;
        lock (_gate) client = _client;
        if (client?.IsConnected != true) throw new InvalidOperationException("MQTT 尚未连接到代理服务器。");
        var builder = _factory.CreateSubscribeOptionsBuilder();
        foreach (var subscription in normalized)
            builder.WithTopicFilter(subscription.Topic, (MqttQualityOfServiceLevel)subscription.QualityOfService,
                false, false, MqttRetainHandling.SendAtSubscribe);
        await client.SubscribeAsync(builder.Build(), cancellationToken);
        lock (_gate)
        {
            foreach (var subscription in normalized)
            {
                var index = _subscriptions.FindIndex(item => string.Equals(item.Topic, subscription.Topic, StringComparison.Ordinal));
                if (index >= 0) _subscriptions[index] = subscription; else _subscriptions.Add(subscription);
            }
        }
    }

    public async Task UnsubscribeAsync(IReadOnlyList<string> topics, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topics);
        var normalized = topics.Select(topic => topic.Trim()).Where(topic => topic.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (normalized.Length == 0) return;
        IMqttClient? client;
        lock (_gate) client = _client;
        if (client?.IsConnected != true) throw new InvalidOperationException("MQTT 尚未连接到代理服务器。");
        var builder = _factory.CreateUnsubscribeOptionsBuilder();
        foreach (var topic in normalized) builder.WithTopicFilter(topic);
        await client.UnsubscribeAsync(builder.Build(), cancellationToken);
        lock (_gate) _subscriptions.RemoveAll(item => normalized.Contains(item.Topic, StringComparer.Ordinal));
    }
    public Task SendToAsync(ReadOnlyMemory<byte> data, string remoteEndpoint, CancellationToken cancellationToken = default)
        => SendAsync(data, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        lock (_gate) _client = null;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var client = _factory.CreateMqttClient();
            var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.ApplicationMessageReceivedAsync += args =>
            {
                var payload = args.ApplicationMessage.PayloadSegment.ToArray();
                Publish(TransportEventKind.Received, args.ApplicationMessage.Topic, payload, Encoding.UTF8.GetString(payload), null);
                return Task.CompletedTask;
            };
            client.DisconnectedAsync += args =>
            {
                if (args.ClientWasConnected && !cancellationToken.IsCancellationRequested)
                    Publish(TransportEventKind.Disconnected, Endpoint, ReadOnlyMemory<byte>.Empty, args.ReasonString, args.Exception);
                ended.TrySetResult(true);
                return Task.CompletedTask;
            };
            var certificates = new List<X509Certificate2>();
            lock (_gate) _client = client;
            try
            {
                SetState(TransportSessionState.Connecting);
                var result = await client.ConnectAsync(BuildOptions(certificates), cancellationToken);
                if (result.ResultCode != MqttClientConnectResultCode.Success)
                    throw new InvalidOperationException($"MQTT 连接被代理拒绝：{result.ResultCode} {result.ReasonString}".Trim());
                BoundLocalEndpoint = Endpoint;
                MqttSubscription[] subscriptions;
                lock (_gate) subscriptions = _subscriptions.ToArray();
                if (subscriptions.Length > 0)
                {
                    var subscribeBuilder = _factory.CreateSubscribeOptionsBuilder();
                    foreach (var subscription in subscriptions)
                        subscribeBuilder.WithTopicFilter(subscription.Topic,
                            (MqttQualityOfServiceLevel)subscription.QualityOfService, false, false, MqttRetainHandling.SendAtSubscribe);
                    await client.SubscribeAsync(subscribeBuilder.Build(), cancellationToken);
                }
                SetState(TransportSessionState.Connected);
                Publish(TransportEventKind.Connected, Endpoint, ReadOnlyMemory<byte>.Empty, null, null);
                await ended.Task.WaitAsync(cancellationToken);
                if (!cancellationToken.IsCancellationRequested)
                    SetState(_options.AutoReconnect ? TransportSessionState.Connecting : TransportSessionState.Faulted);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                SetState(TransportSessionState.Faulted);
                Publish(TransportEventKind.Error, Endpoint, ReadOnlyMemory<byte>.Empty, ex.Message, ex);
                if (!_options.AutoReconnect) break;
                try { await Task.Delay(_options.ReconnectDelay, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            }
            finally
            {
                if (client.IsConnected)
                {
                    try { await client.DisconnectAsync(_factory.CreateClientDisconnectOptionsBuilder().Build(), CancellationToken.None); }
                    catch (Exception) { }
                }
                lock (_gate)
                {
                    if (ReferenceEquals(_client, client)) _client = null;
                }
                client.Dispose();
                foreach (var certificate in certificates) certificate.Dispose();
            }
            if (!_options.AutoReconnect) break;
        }
    }

    private MqttClientOptions BuildOptions(List<X509Certificate2> certificates)
    {
        var builder = _factory.CreateClientOptionsBuilder()
            .WithClientId(string.IsNullOrWhiteSpace(_options.MqttClientId) ? $"embeddesk-{Guid.NewGuid():N}" : _options.MqttClientId)
            .WithTcpServer(_options.RemoteHost, _options.RemotePort)
            .WithCleanSession(_options.MqttCleanSession)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(Math.Clamp(_options.MqttKeepAliveSeconds, 1, 65535)))
            .WithProtocolVersion((MqttProtocolVersion)ValidateProtocolVersion(_options.MqttProtocolVersion));
        if (!string.IsNullOrWhiteSpace(_options.MqttUsername))
            builder.WithCredentials(_options.MqttUsername, _options.MqttPassword ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(_options.MqttWillTopic))
            builder.WithWillTopic(_options.MqttWillTopic.Trim())
                .WithWillPayload(_options.MqttWillPayload)
                .WithWillQualityOfServiceLevel((MqttQualityOfServiceLevel)ValidateQualityOfService(_options.MqttWillQualityOfService))
                .WithWillRetain(_options.MqttWillRetain);
        if (_options.MqttUseTls)
        {
            builder.WithTlsOptions(tls =>
            {
                tls.UseTls();
                if (!string.IsNullOrWhiteSpace(_options.MqttCaCertificatePath))
                {
                    var ca = LoadCertificate(_options.MqttCaCertificatePath, string.Empty);
                    certificates.Add(ca);
                    tls.WithTrustChain(new X509Certificate2Collection(ca));
                }
                if (!string.IsNullOrWhiteSpace(_options.MqttClientCertificatePath))
                {
                    var clientCertificate = LoadCertificate(_options.MqttClientCertificatePath,
                        _options.MqttClientCertificatePassword);
                    certificates.Add(clientCertificate);
                    tls.WithClientCertificates([clientCertificate]);
                }
                tls.WithTargetHost(_options.RemoteHost);
            });
        }
        return builder.Build();
    }

    private static int ValidateQualityOfService(int value) => value is >= 0 and <= 2
        ? value : throw new ArgumentOutOfRangeException(nameof(value), "MQTT QoS must be 0, 1 or 2.");

    private static int ValidateProtocolVersion(int value) => value is 4 or 5
        ? value : throw new ArgumentOutOfRangeException(nameof(value), "MQTT protocol version must be 4 or 5.");

    private static X509Certificate2 LoadCertificate(string path, string password)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("MQTT certificate file was not found.", path);
        var extension = Path.GetExtension(path);
        if (extension.Equals(".pem", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".crt", StringComparison.OrdinalIgnoreCase))
            return X509Certificate2.CreateFromPemFile(path);
        return new X509Certificate2(path, password, X509KeyStorageFlags.EphemeralKeySet);
    }
    private string Endpoint => $"{_options.RemoteHost}:{_options.RemotePort}";

    private void SetState(TransportSessionState state)
    {
        lock (_gate) _state = state;
        Publish(TransportEventKind.StateChanged, null, ReadOnlyMemory<byte>.Empty, null, null);
    }

    private void Publish(TransportEventKind kind, string? remote, ReadOnlyMemory<byte> data, string? text, Exception? error)
    {
        MessageReceived?.Invoke(this, new TransportMessage(DateTimeOffset.Now, Id, kind, State, remote, data, text, error?.ToString()));
    }
}
