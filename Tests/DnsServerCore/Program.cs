using System.Diagnostics;
using System.Net;
using System.Reflection;
using DnsServerCore;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Dns;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

List<Exception> failures = [];
await RunTest("A slow rate-limited client applies stream backpressure", TestBackpressure, failures);
await RunTest("A failed rate-limited response is counted", TestFailedResponseStatistics, failures);
await RunTest("Rate-limited replies preserve the connection", TestSuccessfulResponses, failures);
await RunTest("Rate-limited TSIG replies preserve authentication", TestRateLimitedTsig, failures);
await RunTest("Signed application callbacks retain original request identity", TestSignedApplicationContext, failures);
await RunTest("DNS64 preserves error responses and synthesizes valid answers", TestDns64Errors, failures);

if (failures.Count > 0)
    Environment.ExitCode = 1;

static async Task RunTest(string name, Func<DnsServer, Task> test, List<Exception> failures)
{
    string testDirectory = Path.Combine(FindProjectRoot(), "temp", "dns-stream-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(testDirectory);

    try
    {
        await using LogManager log = new(true, testDirectory);
        await using DnsServer server = new(testDirectory, testDirectory, new IPEndPoint(IPAddress.Any, 0), log, "test.example");
        SetRateLimitExceeded(server);
        await test(server);
        Console.WriteLine("[PASS] " + name);
    }
    catch (Exception ex)
    {
        Console.WriteLine("[FAIL] " + name + ": " + ex.Message);
        failures.Add(ex);
    }
    finally
    {
        Directory.Delete(testDirectory, recursive: true);
    }
}

static string FindProjectRoot()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "DnsServerCore", "DnsServerCore.csproj")))
            return directory.FullName;

        directory = directory.Parent;
    }

    throw new InvalidOperationException("The Technitium project root could not be located.");
}

static void SetRateLimitExceeded(DnsServer server)
{
    IPAddress address = IPAddress.Parse("192.0.2.7");
    Dictionary<NetworkAddress, (long, long)> statistics = new()
    {
        [new NetworkAddress(address, 32)] = (0, 3000)
    };

    FieldInfo field = typeof(DnsServer).GetField("_qpmLimitClientSubnetStats", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The rate-limit statistics field was not found.");
    field.SetValue(server, statistics);

    MethodInfo method = typeof(DnsServer).GetMethod(
        "HasQpmLimitExceeded",
        BindingFlags.Instance | BindingFlags.NonPublic,
        [typeof(IPAddress), typeof(DnsTransportProtocol)])
        ?? throw new InvalidOperationException("The rate-limit check was not found.");
    if (!(bool)method.Invoke(server, [address, DnsTransportProtocol.Tcp])!)
        throw new InvalidOperationException("The fixture did not trigger the TCP rate limit.");
}

static Task StartReadLoop(DnsServer server, ControlledStream stream)
{
    MethodInfo method = typeof(DnsServer).GetMethod("ReadStreamRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The stream request handler was not found.");
    IPEndPoint remote = new(IPAddress.Parse("192.0.2.7"), 53000);
    NameServerAddress local = new(new IPEndPoint(IPAddress.Loopback, 853), DnsTransportProtocol.Tls);
    return (Task)(method.Invoke(server, [stream, remote, local, DnsTransportProtocol.Tls])
        ?? throw new InvalidOperationException("The stream request handler returned no task."));
}

static async Task<byte[]> CreateFrame(ushort identifier)
{
    DnsQuestionRecord question = new("example.com", DnsResourceRecordType.A, DnsClass.IN);
    DnsDatagram request = new(
        identifier, false, DnsOpcode.StandardQuery, false, false, true, false, false, false,
        DnsResponseCode.NoError, [question], null, null, null);
    using MemoryStream output = new();
    using MemoryStream buffer = new();
    await request.WriteToTcpAsync(output, buffer, CancellationToken.None);
    return output.ToArray();
}

static async Task TestBackpressure(DnsServer server)
{
    byte[] frame = await CreateFrame(100);
    byte[] input = Enumerable.Range(0, 20).SelectMany(_ => frame).ToArray();
    using ControlledStream stream = new(input);
    Task readLoop = StartReadLoop(server, stream);

    try
    {
        await stream.WriteStarted.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        if (stream.BytesRead > frame.Length)
            throw new InvalidOperationException($"Read {stream.BytesRead} bytes while the first {frame.Length}-byte response was blocked.");
    }
    finally
    {
        stream.Close();
        await readLoop.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

static async Task TestFailedResponseStatistics(DnsServer server)
{
    byte[] frame = await CreateFrame(101);
    using ControlledStream stream = new(frame);
    Task readLoop = StartReadLoop(server, stream);
    await stream.WriteStarted.WaitAsync(TimeSpan.FromSeconds(5));
    stream.Close();
    await readLoop.WaitAsync(TimeSpan.FromSeconds(5));

    await WaitFor(() => server.StatsManager.TotalDropped >= 1, "The failed rate-limited response was not counted as dropped.");
    if (server.StatsManager.TotalQueries != 1)
        throw new InvalidOperationException($"Expected one rate-limited query, found {server.StatsManager.TotalQueries}.");
}

static async Task TestSuccessfulResponses(DnsServer server)
{
    byte[] first = await CreateFrame(201);
    byte[] second = await CreateFrame(202);
    using ControlledStream stream = new(first.Concat(second).ToArray());
    stream.PermitWrites();
    Task readLoop = StartReadLoop(server, stream);

    try
    {
        await WaitFor(() => server.StatsManager.TotalServerFailure == 2, "Both SERVFAIL responses were not recorded.");
        if (readLoop.IsCompleted)
            throw new InvalidOperationException("The connection closed after a rate-limited response.");

        using MemoryStream responses = new(stream.GetWrittenBytes());
        using MemoryStream buffer = new();
        DnsDatagram response1 = await DnsDatagram.ReadFromTcpAsync(responses, buffer, CancellationToken.None);
        DnsDatagram response2 = await DnsDatagram.ReadFromTcpAsync(responses, buffer, CancellationToken.None);
        if ((response1.Identifier != 201) || (response2.Identifier != 202) ||
            (response1.RCODE != DnsResponseCode.ServerFailure) || (response2.RCODE != DnsResponseCode.ServerFailure))
        {
            throw new InvalidOperationException("The same connection did not receive both expected SERVFAIL responses.");
        }

        if ((server.StatsManager.TotalQueries != 2) || (server.StatsManager.TotalDropped != 0))
            throw new InvalidOperationException("Successfully sent rate-limit responses were counted incorrectly.");
    }
    finally
    {
        stream.Close();
        await readLoop.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

static async Task TestDns64Errors(DnsServer server)
{
    const string configuration = """
    {
      "enableDns64": true,
      "networkGroupMap": { "::/0": "test" },
      "groups": [{
        "name": "test",
        "enableDns64": true,
        "dns64PrefixMap": { "0.0.0.0/0": "64:ff9b::/96" },
        "excludedIpv6": []
      }]
    }
    """;
    IDnsServer dnsServer = DispatchProxy.Create<IDnsServer, Dns64Proxy>();
    Dns64Proxy proxy = (Dns64Proxy)(object)dnsServer;
    using Dns64.App app = new();
    await app.InitializeAsync(dnsServer, configuration);

    DnsQuestionRecord question = new("example.com", DnsResourceRecordType.AAAA, DnsClass.IN);
    DnsDatagram request = new(
        1, false, DnsOpcode.StandardQuery, false, false, true, false, false, false,
        DnsResponseCode.NoError, [question], null, null, null);
    IPEndPoint remote = new(IPAddress.Parse("2001:db8::7"), 53000);

    foreach (DnsResponseCode code in new[] { DnsResponseCode.ServerFailure, DnsResponseCode.Refused, DnsResponseCode.NxDomain })
    {
        DnsDatagram error = new(
            1, true, DnsOpcode.StandardQuery, false, false, true, true, false, false,
            code, [question], null, null, null);
        DnsDatagram result = await app.PostProcessAsync(request, remote, DnsTransportProtocol.Tls, error);
        if ((result.RCODE != code) || (proxy.QueryCount != 0))
            throw new InvalidOperationException($"DNS64 changed {code} or initiated a replacement A lookup.");
    }

    DnsDatagram noData = new(
        1, true, DnsOpcode.StandardQuery, false, false, true, true, false, false,
        DnsResponseCode.NoError, [question], null, null, null);
    DnsDatagram synthesized = await app.PostProcessAsync(request, remote, DnsTransportProtocol.Tls, noData);
    if ((proxy.QueryCount != 1) || (synthesized.RCODE != DnsResponseCode.NoError) ||
        (synthesized.Answer.Count != 1) || (synthesized.Answer[0].Type != DnsResourceRecordType.AAAA))
    {
        throw new InvalidOperationException("DNS64 did not synthesize an AAAA answer for a successful NODATA response.");
    }
}

static async Task TestRateLimitedTsig(DnsServer server)
{
    TsigKey key = new("integration-test.example", TsigAlgorithm.HMAC_SHA256);
    TsigKey wrongKey = new("integration-test.example", TsigAlgorithm.HMAC_SHA256);
    server.TsigKeys = new Dictionary<string, TsigKey> { [key.KeyName] = key };

    DnsQuestionRecord question = new("example.com", DnsResourceRecordType.A, DnsClass.IN);
    DnsDatagram request = new(
        301, false, DnsOpcode.StandardQuery, false, false, true, false, false, false,
        DnsResponseCode.NoError, [question], null, null, null);
    DnsDatagram signed = request.SignRequest(key, 300);
    DnsDatagram invalid = request.SignRequest(wrongKey, 300);
    using MemoryStream payload = new();
    using MemoryStream buffer = new();
    await signed.WriteToTcpAsync(payload, buffer, CancellationToken.None);
    await invalid.WriteToTcpAsync(payload, buffer, CancellationToken.None);

    using ControlledStream stream = new(payload.ToArray());
    stream.PermitWrites();
    Task readLoop = StartReadLoop(server, stream);
    try
    {
        await WaitFor(() => server.StatsManager.TotalQueries == 2, "Both TSIG responses were not recorded.");
        using MemoryStream responses = new(stream.GetWrittenBytes());
        DnsDatagram validResponse = await DnsDatagram.ReadFromTcpAsync(responses, buffer, CancellationToken.None);
        DnsDatagram invalidResponse = await DnsDatagram.ReadFromTcpAsync(responses, buffer, CancellationToken.None);

        if (!validResponse.VerifySignedResponse(signed, key, out DnsDatagram unsignedResponse, out _, out _, out _, out string error))
            throw new InvalidOperationException("The rate-limited response could not be authenticated: " + error);
        if (unsignedResponse.RCODE != DnsResponseCode.ServerFailure)
            throw new InvalidOperationException("The authenticated rate-limited response was not SERVFAIL.");
        if ((invalidResponse.RCODE != DnsResponseCode.NotAuth) || (invalidResponse.TsigError != DnsTsigError.BADSIG))
            throw new InvalidOperationException("An invalid TSIG signature was not rejected.");
    }
    finally
    {
        stream.Close();
        await readLoop.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

static async Task TestSignedApplicationContext(DnsServer server)
{
    static async Task<DnsDatagram> ReadWire(DnsDatagram datagram)
    {
        using MemoryStream payload = new();
        using MemoryStream buffer = new();
        await datagram.WriteToTcpAsync(payload, buffer, CancellationToken.None);
        payload.Position = 0;
        return await DnsDatagram.ReadFromTcpAsync(payload, buffer, CancellationToken.None);
    }

    TsigKey key = new("context-test.example", TsigAlgorithm.HMAC_SHA256);
    server.TsigKeys = new Dictionary<string, TsigKey> { [key.KeyName] = key };
    DnsDatagram request = new(
        302, false, DnsOpcode.StandardQuery, false, false, true, false, false, false,
        DnsResponseCode.NoError, [new DnsQuestionRecord("context-test.example", DnsResourceRecordType.A, DnsClass.IN)],
        null, null, null);
    DnsDatagram signed = await ReadWire(request.SignRequest(key, 300));
    RequestContextHandler handler = new();
    object manager = server.DnsApplicationManager;
    manager.GetType().GetField("_dnsRequestBlockingHandlers", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(manager, new IDnsRequestBlockingHandler[] { handler });
    manager.GetType().GetField("_dnsPostProcessors", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(manager, new IDnsPostProcessor[] { handler });
    MethodInfo process = typeof(DnsServer).GetMethod("ProcessRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    DnsDatagram response = await (Task<DnsDatagram>)process.Invoke(
        server, [signed, new IPEndPoint(IPAddress.Parse("192.0.2.7"), 53000), DnsTransportProtocol.Tls, true])!;

    if (handler.BlockingRequest is null || handler.BlockingRequest.IsSigned ||
        !ReferenceEquals(handler.PostProcessingRequest, signed) ||
        !ReferenceEquals(DnsRequestContext.GetOriginalRequest(handler.BlockingRequest), signed))
    {
        throw new InvalidOperationException("Signed and unsigned callbacks did not share the original request identity.");
    }
    response = await ReadWire(response);
    if (!response.VerifySignedResponse(signed, key, out _, out _, out _, out _, out string error))
        throw new InvalidOperationException("Application processing changed TSIG response authentication: " + error);
}

static async Task WaitFor(Func<bool> condition, string message)
{
    Stopwatch wait = Stopwatch.StartNew();
    while (!condition())
    {
        if (wait.Elapsed > TimeSpan.FromSeconds(3))
            throw new InvalidOperationException(message);

        await Task.Delay(10);
    }
}

sealed class ControlledStream(byte[] input) : Stream
{
    private readonly TaskCompletionSource _writeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _writeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MemoryStream _written = new();
    private int _position;

    public Task WriteStarted => _writeStarted.Task;
    public int BytesRead => Volatile.Read(ref _position);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public void PermitWrites() => _writeGate.TrySetResult();

    public byte[] GetWrittenBytes()
    {
        lock (_written)
            return _written.ToArray();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_closed.Task.IsCompleted)
            return ValueTask.FromResult(0);

        int count = Math.Min(buffer.Length, input.Length - _position);
        if (count > 0)
        {
            input.AsMemory(_position, count).CopyTo(buffer);
            Interlocked.Add(ref _position, count);
            return ValueTask.FromResult(count);
        }

        return new ValueTask<int>(WaitForClose(cancellationToken));
    }

    private async Task<int> WaitForClose(CancellationToken cancellationToken)
    {
        await _closed.Task.WaitAsync(cancellationToken);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _writeStarted.TrySetResult();
        await _writeGate.Task.WaitAsync(cancellationToken);
        lock (_written)
            _written.Write(buffer.Span);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closed.TrySetResult();
            _writeGate.TrySetException(new IOException("The test client closed the stream."));
        }
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

sealed class RequestContextHandler : IDnsRequestBlockingHandler, IDnsPostProcessor
{
    public DnsDatagram? BlockingRequest { get; private set; }
    public DnsDatagram? PostProcessingRequest { get; private set; }

    public Task<bool> IsAllowedAsync(DnsDatagram request, IPEndPoint remoteEP) => Task.FromResult(false);

    public Task<DnsDatagram?> ProcessRequestAsync(DnsDatagram request, IPEndPoint remoteEP)
    {
        BlockingRequest = request;
        return Task.FromResult<DnsDatagram?>(new DnsDatagram(
            request.Identifier, true, DnsOpcode.StandardQuery, false, false, true, true, false, false,
            DnsResponseCode.NxDomain, request.Question, null, null, null));
    }

    public Task<DnsDatagram?> PostProcessAsync(DnsDatagram request, IPEndPoint remoteEP, DnsTransportProtocol protocol, DnsDatagram response)
    {
        PostProcessingRequest = request;
        return Task.FromResult<DnsDatagram?>(response);
    }
}

public class Dns64Proxy : DispatchProxy
{
    public int QueryCount { get; private set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if ((targetMethod?.Name != nameof(IDnsServer.DirectQueryAsync)) || (args?[0] is not DnsQuestionRecord question))
            throw new InvalidOperationException("Unexpected DNS64 server call.");

        QueryCount++;
        DnsResourceRecord answer = new(question.Name, DnsResourceRecordType.A, question.Class, 60, new DnsARecordData(IPAddress.Parse("203.0.113.8")));
        DnsDatagram response = new(
            1, true, DnsOpcode.StandardQuery, false, false, true, true, false, false,
            DnsResponseCode.NoError, [question], [answer], null, null);
        return Task.FromResult(response);
    }
}
