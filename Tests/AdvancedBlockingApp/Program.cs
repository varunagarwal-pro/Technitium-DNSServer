using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AdvancedBlocking;
using DnsServerCore.ApplicationCommon;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

const string configuration = """
{
  "enableBlocking": true,
  "enableDecisionLogging": true,
  "blockingAnswerTtl": 30,
  "blockListUrlUpdateIntervalHours": 24,
  "blockListUrlUpdateIntervalMinutes": 0,
  "localEndPointGroupMap": {},
  "networkGroupMap": {
    "10.13.13.0/24": "test"
  },
  "groups": [
    {
      "name": "test",
      "enableBlocking": true,
      "blockAsNxDomain": true,
      "blockingAddresses": ["0.0.0.0", "::"],
      "allowed": ["allowed.example"],
      "blocked": [],
      "allowListUrls": [],
      "blockListUrls": [],
      "allowedRegex": [],
      "blockedRegex": ["^(a+)+$", "^blocked\\.example$"],
      "regexAllowListUrls": [],
      "regexBlockListUrls": [],
      "adblockListUrls": [],
      "adblockRules": ["||rewritten.example^$dnsrewrite=1.2.3.4"]
    }
  ]
}
""";

string testDirectory = Path.Combine(FindProjectRoot(), "temp", "advanced-blocking-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testDirectory);
string appFolder = Path.Combine(testDirectory, "app");
FakeDnsServerProxy.AppFolderPath = appFolder;
IDnsServer dnsServer = DispatchProxy.Create<IDnsServer, FakeDnsServerProxy>();
FakeDnsServerProxy proxy = (FakeDnsServerProxy)(object)dnsServer;
App app = new();

try
{
    await app.InitializeAsync(dnsServer, configuration);

    string pathologicalDomain = new string('a', 26) + "-";
    Stopwatch timeoutQueries = Stopwatch.StartNew();
    DnsDatagram? firstResult = await ProcessQuery(app, pathologicalDomain);
    DnsDatagram? secondResult = await ProcessQuery(app, pathologicalDomain);
    timeoutQueries.Stop();

    if ((firstResult is not null) || (secondResult is not null))
        throw new InvalidOperationException("A timed-out pattern must count as no match.");

    if (timeoutQueries.Elapsed > TimeSpan.FromSeconds(1))
        throw new InvalidOperationException($"Timed-out queries took too long: {timeoutQueries.Elapsed}.");

    int timeoutLogCount = proxy.LogMessages.Count(message =>
        message.Contains("regex match timed out", StringComparison.OrdinalIgnoreCase));
    if (timeoutLogCount != 1)
        throw new InvalidOperationException($"Expected one timeout log, found {timeoutLogCount}.");
    if (!proxy.LogMessages.Any(message => message.Contains("50 ms", StringComparison.Ordinal)))
        throw new InvalidOperationException("The timeout diagnostic did not report the configured 50 ms limit.");

    DnsDatagram? normalResult = await ProcessQuery(app, "blocked.example");
    if ((normalResult is null) || (normalResult.RCODE != DnsResponseCode.NxDomain))
        throw new InvalidOperationException("A non-pathological regex must still block its matching domain.");

    DnsDatagram? rewriteResult = await ProcessQuery(app, "rewritten.example");
    if ((rewriteResult?.Answer is null) ||
        (rewriteResult.Answer.Count != 1) ||
        (rewriteResult.Answer[0].RDATA is not DnsARecordData rewrittenAddress) ||
        !rewrittenAddress.Address.Equals(IPAddress.Parse("1.2.3.4")))
    {
        throw new InvalidOperationException("The inline DNS rewrite rule did not return its configured A record.");
    }

    DnsQuestionRecord cnameQuestion = new("source.example", DnsResourceRecordType.A, DnsClass.IN);
    DnsDatagram cnameResponse = new(
        1,
        true,
        DnsOpcode.StandardQuery,
        false,
        false,
        true,
        true,
        false,
        false,
        DnsResponseCode.NoError,
        [cnameQuestion],
        [new DnsResourceRecord("source.example", DnsResourceRecordType.CNAME, DnsClass.IN, 60, new DnsCNAMERecordData("blocked.example"))],
        null,
        null,
        1232);
    DnsDatagram? cloakedResult = await app.PostProcessAsync(
        CreateRequest("source.example"),
        new IPEndPoint(IPAddress.Parse("10.13.13.7"), 53000),
        DnsTransportProtocol.Tls,
        cnameResponse);
    if ((cloakedResult is null) || (cloakedResult.RCODE != DnsResponseCode.NxDomain))
        throw new InvalidOperationException("The CNAME-cloaking test query was not blocked.");

    DnsDatagram? allowedResult = await ProcessQuery(app, "allowed.example");
    if (allowedResult is not null)
        throw new InvalidOperationException("An explicitly allowed query must continue through normal resolution.");

    string[] decisionLogs = proxy.LogMessages
        .Where(message => message.Contains("\"eventName\":\"advanced_blocking.decision\"", StringComparison.Ordinal))
        .ToArray();
    if (decisionLogs.Length != 3)
        throw new InvalidOperationException($"Expected three decision logs for a block, rewrite, and CNAME block, found {decisionLogs.Length}. Captured logs: {string.Join(Environment.NewLine, proxy.LogMessages)}");

    AssertDecisionLog(decisionLogs, "blocked.example", "block", "^blocked\\.example$", "inline");
    AssertDecisionLog(decisionLogs, "rewritten.example", "rewrite", "rewritten.example", "inline");
    AssertDecisionLog(decisionLogs, "source.example", "block", "^blocked\\.example$", "inline", "blocked.example", true);

    Console.WriteLine("[PASS] Public handler skips timed-out regexes and logs each pattern once.");
    Console.WriteLine("[PASS] Public handler still applies a normal matching regex.");
    Console.WriteLine("[PASS] Public handler logs block, rewrite, and CNAME decisions with device, client IP, profile, rule, and list.");
    Console.WriteLine("[PASS] Allowed queries do not emit block/rewrite decision logs.");

    await TestDecisionLoggingDisabledByDefault(dnsServer, proxy, configuration);
    await TestRegexListPatternReuse(dnsServer, testDirectory);
    await TestAdBlockListPatternReuse(dnsServer, testDirectory);
    await TestCrossListCancellationPreservesParent(dnsServer, configuration, testDirectory);
    await TestAdBlockPolicyReloadIsCoherent(dnsServer, configuration, testDirectory);
    await TestAdBlockPolicyReloadIsCoherent(dnsServer, configuration, testDirectory, signed: true);
    await TestDuplicateRegexFeedDelay(dnsServer, configuration, testDirectory);
}
finally
{
    app.Dispose();
    Directory.Delete(testDirectory, recursive: true);
}

static string FindProjectRoot()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "Tests", "AdvancedBlockingApp", "AdvancedBlockingApp.Tests.csproj")))
            return directory.FullName;

        directory = directory.Parent;
    }

    throw new InvalidOperationException("The Technitium project root could not be located.");
}

static async Task TestDecisionLoggingDisabledByDefault(IDnsServer dnsServer, FakeDnsServerProxy proxy, string configuration)
{
    string defaultConfiguration = configuration.Replace(
        "\"enableDecisionLogging\": true,",
        "",
        StringComparison.Ordinal);
    if (defaultConfiguration == configuration)
        throw new InvalidOperationException("The decision-logging test did not remove the opt-in setting.");

    foreach (string config in new[]
    {
        defaultConfiguration,
        configuration.Replace("\"enableDecisionLogging\": true", "\"enableDecisionLogging\": false", StringComparison.Ordinal)
    })
    {
        int before = proxy.LogMessages.Count(message =>
            message.Contains("\"eventName\":\"advanced_blocking.decision\"", StringComparison.Ordinal));
        using App app = new();
        await app.InitializeAsync(dnsServer, config);
        DnsDatagram? result = await ProcessQuery(app, "blocked.example");
        if ((result is null) || (result.RCODE != DnsResponseCode.NxDomain))
            throw new InvalidOperationException("Disabling decision logging must not change blocking behavior.");

        int after = proxy.LogMessages.Count(message =>
            message.Contains("\"eventName\":\"advanced_blocking.decision\"", StringComparison.Ordinal));
        if (after != before)
            throw new InvalidOperationException("Decision logging must be disabled when the setting is absent or false.");
    }

    Console.WriteLine("[PASS] Decision logging is opt-in and does not change blocking behavior.");
}

static Task<DnsDatagram?> ProcessQuery(App app, string domain)
{
    return app.ProcessRequestAsync(
        CreateRequest(domain),
        new IPEndPoint(IPAddress.Parse("10.13.13.7"), 53000));
}

static DnsDatagram CreateRequest(string domain)
{
    DnsQuestionRecord question = new(domain, DnsResourceRecordType.A, DnsClass.IN);
    DnsDatagram request = new(
        1,
        false,
        DnsOpcode.StandardQuery,
        false,
        false,
        true,
        false,
        false,
        false,
        DnsResponseCode.NoError,
        [question],
        null,
        null,
        null,
        1232);

    request.SetMetadata(new NameServerAddress(
        new Uri("https://varun-phone.safe.agrawal.pro/dns-query"),
        IPAddress.Loopback));

    return request;
}

static void AssertDecisionLog(string[] logs, string query, string action, string rule, string list, string? evaluatedDomain = null, bool cnameCloaked = false)
{
    JsonElement eventData = default;
    bool found = false;
    foreach (string message in logs)
    {
        using JsonDocument document = JsonDocument.Parse(message);
        JsonElement entry = document.RootElement;
        if (entry.GetProperty("query").GetString() == query)
        {
            eventData = entry.Clone();
            found = true;
            break;
        }
    }

    if (!found)
        throw new InvalidOperationException($"No decision log found for '{query}'.");

    if (eventData.GetProperty("action").GetString() != action ||
        eventData.GetProperty("rule").GetString() != rule ||
        eventData.GetProperty("list").GetString() != list ||
        eventData.GetProperty("device").GetString() != "varun-phone.safe.agrawal.pro" ||
        eventData.GetProperty("clientIp").GetString() != "10.13.13.7" ||
        eventData.GetProperty("profile").GetString() != "test" ||
        eventData.GetProperty("evaluatedDomain").GetString() != (evaluatedDomain ?? query) ||
        eventData.GetProperty("cnameCloaked").GetBoolean() != cnameCloaked)
    {
        throw new InvalidOperationException($"Decision log for '{query}' did not contain the expected action, rule, list, device, client IP, and profile.");
    }
}

static async Task TestRegexListPatternReuse(IDnsServer dnsServer, string testDirectory)
{
    string feedPath = Path.Combine(testDirectory, "regex-feed.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(feedPath)!);
    File.WriteAllLines(feedPath, ["^unchanged\\.example$", "^removed\\.example$"], new UTF8Encoding(false));

    Type listType = typeof(App).GetNestedType("RegexList", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The private RegexList type was not found.");
    object list = Activator.CreateInstance(listType, [dnsServer, new Uri(feedPath), false])
        ?? throw new InvalidOperationException("The RegexList instance was not created.");

    await (Task)(listType.GetMethod("LoadAsync")!.Invoke(list, null)
        ?? throw new InvalidOperationException("RegexList.LoadAsync returned no task."));

    FieldInfo regexListField = listType.GetField("_regexListZone", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The RegexList snapshot field was not found.");
    IReadOnlyList<Regex> previousPatterns = (IReadOnlyList<Regex>)regexListField.GetValue(list)!;
    Regex unchangedPattern = previousPatterns.Single(regex => regex.ToString() == "^unchanged\\.example$");

    File.WriteAllLines(feedPath, ["^unchanged\\.example$", "^added\\.example$"], new UTF8Encoding(false));
    File.SetLastWriteTimeUtc(feedPath, DateTime.UtcNow.AddMinutes(2));
    bool updated = await (Task<bool>)(listType.GetMethod("UpdateAsync")!.Invoke(list, null)
        ?? throw new InvalidOperationException("RegexList.UpdateAsync returned no task."));
    if (!updated)
        throw new InvalidOperationException("The changed RegexList feed was not applied.");

    IReadOnlyList<Regex> updatedPatterns = (IReadOnlyList<Regex>)regexListField.GetValue(list)!;
    if (!updatedPatterns.Any(regex => ReferenceEquals(regex, unchangedPattern)))
        throw new InvalidOperationException("The unchanged RegexList pattern was recompiled during reload.");
    if (updatedPatterns.Any(regex => regex.ToString() == "^removed\\.example$") ||
        !updatedPatterns.Any(regex => regex.ToString() == "^added\\.example$"))
    {
        throw new InvalidOperationException("The RegexList snapshot did not reflect the changed feed contents.");
    }

    object?[] matchArguments = ["added.example", null];
    bool addedPatternMatches = (bool)listType.GetMethod("IsMatchFound")!.Invoke(list, matchArguments)!;
    if (!addedPatternMatches)
        throw new InvalidOperationException("The reloaded RegexList does not match the newly added pattern.");

    Regex[] publishedPatterns = ((System.Collections.IEnumerable)listType.GetField("_regexListZone", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(list)!)
        .Cast<Regex>()
        .ToArray();
    Regex unchangedPatternAfterReload = publishedPatterns.Single(regex => regex.ToString() == "^unchanged\\.example$");
    string cachedListPath = (string)listType.BaseType!.GetField("_listFilePath", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(list)!;
    File.Delete(cachedListPath);
    listType.GetMethod("LoadListZone", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(list, null);
    Regex[] patternsAfterReadFailure = ((System.Collections.IEnumerable)listType.GetField("_regexListZone", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(list)!)
        .Cast<Regex>()
        .ToArray();
    if (!ReferenceEquals(unchangedPatternAfterReload, patternsAfterReadFailure.Single(regex => regex.ToString() == "^unchanged\\.example$")) ||
        !patternsAfterReadFailure.Any(regex => regex.ToString() == "^added\\.example$"))
    {
        throw new InvalidOperationException("A failed RegexList reload replaced the active snapshot.");
    }

    Console.WriteLine("[PASS] RegexList reload reuses patterns, publishes changed content, and preserves the snapshot on read failure.");
}

static async Task TestAdBlockListPatternReuse(IDnsServer dnsServer, string testDirectory)
{
    string feedPath = Path.Combine(testDirectory, "adblock-feed.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(feedPath)!);
    File.WriteAllLines(feedPath, ["||unchanged-*.example^", "||removed-*.example^"], new UTF8Encoding(false));

    Type listType = typeof(App).GetNestedType("AdBlockList", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The private AdBlockList type was not found.");
    object list = Activator.CreateInstance(listType, [dnsServer, new Uri(feedPath)])
        ?? throw new InvalidOperationException("The AdBlockList instance was not created.");

    await (Task)(listType.GetMethod("LoadAsync")!.Invoke(list, null)
        ?? throw new InvalidOperationException("AdBlockList.LoadAsync returned no task."));

    PropertyInfo rawRulesProperty = listType.GetProperty("RawRules")!
        ?? throw new InvalidOperationException("The AdBlockList raw rules property was not found.");
    IReadOnlyList<object> previousRules = ((System.Collections.IEnumerable)rawRulesProperty.GetValue(list)!)
        .Cast<object>()
        .ToArray();
    Regex unchangedPattern = GetAdBlockRegex(previousRules, "unchanged-*.example");

    File.WriteAllLines(feedPath, ["||unchanged-*.example^", "||added-*.example^"], new UTF8Encoding(false));
    File.SetLastWriteTimeUtc(feedPath, DateTime.UtcNow.AddMinutes(2));
    bool updated = await (Task<bool>)(listType.GetMethod("UpdateAsync")!.Invoke(list, null)
        ?? throw new InvalidOperationException("AdBlockList.UpdateAsync returned no task."));
    if (!updated)
        throw new InvalidOperationException("The changed AdBlockList feed was not applied.");

    IReadOnlyList<object> updatedRules = ((System.Collections.IEnumerable)rawRulesProperty.GetValue(list)!)
        .Cast<object>()
        .ToArray();
    if (!ReferenceEquals(GetAdBlockRegex(updatedRules, "unchanged-*.example"), unchangedPattern))
        throw new InvalidOperationException("The unchanged AdBlock regex was recompiled during reload.");
    if (updatedRules.Any(rule => (string?)rule.GetType().GetProperty("Domain")?.GetValue(rule) == "removed-*.example") ||
        !updatedRules.Any(rule => (string?)rule.GetType().GetProperty("Domain")?.GetValue(rule) == "added-*.example"))
    {
        throw new InvalidOperationException("The AdBlockList snapshot did not reflect the changed feed contents.");
    }

    object publishedRules = rawRulesProperty.GetValue(list)!;
    string cachedListPath = (string)listType.BaseType!.GetField("_listFilePath", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(list)!;
    File.Delete(cachedListPath);
    listType.GetMethod("LoadListZone", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(list, null);
    if (!ReferenceEquals(publishedRules, rawRulesProperty.GetValue(list)))
        throw new InvalidOperationException("A failed AdBlockList reload replaced the active snapshot.");

    Console.WriteLine("[PASS] AdBlockList reload reuses patterns, publishes changed content, and preserves the snapshot on read failure.");
}

static async Task TestCrossListCancellationPreservesParent(IDnsServer dnsServer, string configuration, string testDirectory)
{
    string feedPath = Path.Combine(testDirectory, "badfilter-feed.txt");
    File.WriteAllLines(feedPath, [
        "||ads.parent.example^$badfilter",
        "||marker.example^$badfilter",
        "|identity.example|$badfilter",
        "||typed.example^$dnstype=A,badfilter",
        "||same-modifier.example^$badfilter,important,dnstype=A",
        "@@||ads.allowparent.example^$badfilter"
    ], new UTF8Encoding(false));

    string feedUrl = JsonSerializer.Serialize(new Uri(feedPath).AbsoluteUri);
    string testConfiguration = configuration
        .Replace("\"adblockListUrls\": []", $"\"adblockListUrls\": [{feedUrl}]", StringComparison.Ordinal)
        .Replace(
            "\"adblockRules\": [\"||rewritten.example^$dnsrewrite=1.2.3.4\"]",
            "\"adblockRules\": [\"||parent.example^\", \"||ads.parent.example^\", \"||marker.example^\", \"||identity.example^\", \"||typed.example^\", \"||same-modifier.example^$dnstype=A,important\", \"||allowparent.example^\", \"@@||allowparent.example^\", \"@@||ads.allowparent.example^\"]",
            StringComparison.Ordinal);

    using App app = new();
    await app.InitializeAsync(dnsServer, testConfiguration);

    Stopwatch wait = Stopwatch.StartNew();
    while (await ProcessQuery(app, "marker.example") is not null)
    {
        if (wait.Elapsed > TimeSpan.FromSeconds(5))
            throw new InvalidOperationException("The cross-list cancellation fixture did not finish loading.");

        await Task.Delay(20);
    }

    DnsDatagram? result = await ProcessQuery(app, "ads.parent.example");
    if ((result is null) || (result.RCODE != DnsResponseCode.NxDomain))
        throw new InvalidOperationException("Cancelling a child rule incorrectly disabled its active parent block.");

    Console.WriteLine("[PASS] A cancelled child rule does not hide an active parent block.");

    DnsDatagram? identityResult = await ProcessQuery(app, "sub.identity.example");
    if ((identityResult is null) || (identityResult.RCODE != DnsResponseCode.NxDomain))
        throw new InvalidOperationException("An exact-rule cancellation incorrectly disabled a suffix block.");

    Console.WriteLine("[PASS] Exact-rule cancellation does not disable a suffix block.");

    DnsDatagram? typedResult = await ProcessQuery(app, "typed.example");
    if ((typedResult is null) || (typedResult.RCODE != DnsResponseCode.NxDomain))
        throw new InvalidOperationException("A type-specific cancellation incorrectly disabled a broader block.");

    DnsDatagram? equivalentResult = await ProcessQuery(app, "same-modifier.example");
    if (equivalentResult is not null)
        throw new InvalidOperationException("Matching modifiers in a different order were not cancelled.");

    DnsDatagram? allowedResult = await ProcessQuery(app, "ads.allowparent.example");
    if (allowedResult is not null)
        throw new InvalidOperationException("Cancelling a child allow rule incorrectly hid its active parent allow rule.");

    Console.WriteLine("[PASS] Modifier-specific cancellations and parent allow rules preserve their independent scope.");
}

static async Task TestAdBlockPolicyReloadIsCoherent(IDnsServer dnsServer, string configuration, string testDirectory, bool signed = false)
{
    string feedPath = Path.Combine(testDirectory, signed ? "signed-policy-reload-feed.txt" : "policy-reload-feed.txt");
    File.WriteAllLines(feedPath, [
        "||oldblock.example^",
        "||inlineblock.example^$badfilter",
        "||reload-marker.example^"
    ], new UTF8Encoding(false));
    string feedUrl = JsonSerializer.Serialize(new Uri(feedPath).AbsoluteUri);
    string testConfiguration = configuration
        .Replace("\"blockedRegex\": [\"^(a+)+$\", \"^blocked\\\\.example$\"]", "\"blockedRegex\": []", StringComparison.Ordinal)
        .Replace("\"adblockListUrls\": []", $"\"adblockListUrls\": [{feedUrl}]", StringComparison.Ordinal)
        .Replace("\"adblockRules\": [\"||rewritten.example^$dnsrewrite=1.2.3.4\"]", "\"adblockRules\": [\"||inlineblock.example^\"]", StringComparison.Ordinal);

    using App app = new();
    await app.InitializeAsync(dnsServer, testConfiguration);
    Stopwatch wait = Stopwatch.StartNew();
    while ((await ProcessQuery(app, "reload-marker.example"))?.RCODE != DnsResponseCode.NxDomain)
    {
        if (wait.Elapsed > TimeSpan.FromSeconds(5))
            throw new InvalidOperationException("The AdBlock reload fixture did not finish loading.");

        await Task.Delay(20);
    }

    if (((await ProcessQuery(app, "oldblock.example"))?.RCODE != DnsResponseCode.NxDomain) ||
        (await ProcessQuery(app, "inlineblock.example")) is not null)
    {
        throw new InvalidOperationException("The initial AdBlock policy did not include its cross-list cancellation.");
    }

    System.Collections.IDictionary lists = (System.Collections.IDictionary)(typeof(App)
        .GetField("_allAdBlockListZones", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(app)!);
    object list = lists[new Uri(feedPath)] ?? throw new InvalidOperationException("The AdBlock feed was not found.");
    IPEndPoint remoteEP = new(IPAddress.Parse("10.13.13.7"), 53000);
    DnsDatagram resolvingRequest = CreateRequest("newblock.example");
    DnsDatagram postProcessingRequest = resolvingRequest;
    if (signed)
    {
        TsigKey key = new("policy-test.example", TsigAlgorithm.HMAC_SHA256);
        using MemoryStream payload = new();
        using MemoryStream buffer = new();
        await resolvingRequest.SignRequest(key, 300).WriteToTcpAsync(payload, buffer, CancellationToken.None);
        payload.Position = 0;
        postProcessingRequest = await DnsDatagram.ReadFromTcpAsync(payload, buffer, CancellationToken.None);
        if (!postProcessingRequest.VerifySignedRequest(new Dictionary<string, TsigKey> { [key.KeyName] = key }, out resolvingRequest, out _))
            throw new InvalidOperationException("The signed policy fixture did not authenticate.");
        DnsRequestContext.Associate(resolvingRequest, postProcessingRequest);
    }
    DnsDatagram allowanceRequest = CreateRequest("newblock.example");
    await app.IsAllowedAsync(allowanceRequest, remoteEP);
    if (await app.ProcessRequestAsync(resolvingRequest, remoteEP) is not null)
        throw new InvalidOperationException("The original policy unexpectedly blocked the resolving query.");

    File.WriteAllLines(feedPath, ["||newblock.example^", "||reload-marker.example^"], new UTF8Encoding(false));
    File.SetLastWriteTimeUtc(feedPath, DateTime.UtcNow.AddMinutes(2));
    bool updated = await (Task<bool>)(list.GetType().GetMethod("UpdateAsync")!.Invoke(list, null)
        ?? throw new InvalidOperationException("The AdBlock feed update returned no task."));
    if (!updated)
        throw new InvalidOperationException("The changed AdBlock feed was not loaded.");

    if (((await ProcessQuery(app, "oldblock.example"))?.RCODE != DnsResponseCode.NxDomain) ||
        (await ProcessQuery(app, "newblock.example")) is not null ||
        (await ProcessQuery(app, "inlineblock.example")) is not null)
    {
        throw new InvalidOperationException("Queries observed a mixture of old cancellation keys and new AdBlock rules.");
    }

    System.Collections.IDictionary groups = (System.Collections.IDictionary)(typeof(App)
        .GetField("_groups", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(app)!);
    object group = groups["test"] ?? throw new InvalidOperationException("The AdBlock test group was not found.");
    group.GetType().GetMethod("RefreshGroupCancelKeys")!.Invoke(group, null);

    if ((await ProcessQuery(app, "oldblock.example")) is not null ||
        ((await ProcessQuery(app, "newblock.example"))?.RCODE != DnsResponseCode.NxDomain) ||
        ((await ProcessQuery(app, "inlineblock.example"))?.RCODE != DnsResponseCode.NxDomain))
    {
        throw new InvalidOperationException("The updated AdBlock policy did not publish its rules and cancellations together.");
    }

    if (await app.ProcessRequestAsync(allowanceRequest, remoteEP) is not null)
        throw new InvalidOperationException("The policy changed between allowance and blocking callbacks.");

    DnsDatagram cnameResponse = new(
        resolvingRequest.Identifier, true, DnsOpcode.StandardQuery, false, false, true, true,
        false, false, DnsResponseCode.NoError, resolvingRequest.Question,
        [new DnsResourceRecord("newblock.example", DnsResourceRecordType.CNAME, DnsClass.IN, 60,
            new DnsCNAMERecordData("oldblock.example"))], null, null, 1232);
    DnsDatagram? result = await app.PostProcessAsync(postProcessingRequest, remoteEP, DnsTransportProtocol.Tls, cnameResponse);
    if (result?.RCODE != DnsResponseCode.NxDomain)
        throw new InvalidOperationException("A refresh between resolution callbacks bypassed the original CNAME blocking policy.");

    Console.WriteLine($"[PASS] AdBlock reload publishes one policy (signed: {signed}).");
    Console.WriteLine($"[PASS] Allowance, blocking, and CNAME callbacks retain the original policy (signed: {signed}).");
}

static async Task TestDuplicateRegexFeedDelay(IDnsServer dnsServer, string configuration, string testDirectory)
{
    string feedPath = Path.Combine(testDirectory, "duplicate-regex-feed.txt");
    File.WriteAllLines(feedPath, Enumerable.Repeat("^(a+)+$", 20).Append("^regex-marker\\.example$"), new UTF8Encoding(false));

    string feedUrl = JsonSerializer.Serialize(new Uri(feedPath).AbsoluteUri);
    string testConfiguration = configuration
        .Replace("\"blockedRegex\": [\"^(a+)+$\", \"^blocked\\\\.example$\"]", "\"blockedRegex\": []", StringComparison.Ordinal)
        .Replace("\"regexBlockListUrls\": []", $"\"regexBlockListUrls\": [{feedUrl}]", StringComparison.Ordinal);

    using App app = new();
    await app.InitializeAsync(dnsServer, testConfiguration);

    Stopwatch wait = Stopwatch.StartNew();
    while ((await ProcessQuery(app, "regex-marker.example"))?.RCODE != DnsResponseCode.NxDomain)
    {
        if (wait.Elapsed > TimeSpan.FromSeconds(5))
            throw new InvalidOperationException("The duplicate-regex fixture did not finish loading.");

        await Task.Delay(20);
    }

    Stopwatch queryTime = Stopwatch.StartNew();
    DnsDatagram? result = await ProcessQuery(app, new string('a', 26) + "-");
    queryTime.Stop();
    if ((result is not null) || (queryTime.Elapsed > TimeSpan.FromMilliseconds(500)))
        throw new InvalidOperationException($"Repeated regexes delayed a single query for {queryTime.Elapsed}.");

    Console.WriteLine("[PASS] Duplicate regex feed entries do not multiply a timeout.");

    string repeatedPatterns = JsonSerializer.Serialize(Enumerable.Repeat("^(a+)+$", 20).ToArray());
    string inlineConfiguration = configuration.Replace(
        "\"blockedRegex\": [\"^(a+)+$\", \"^blocked\\\\.example$\"]",
        $"\"blockedRegex\": {repeatedPatterns}",
        StringComparison.Ordinal);
    using App inlineApp = new();
    await inlineApp.InitializeAsync(dnsServer, inlineConfiguration);

    queryTime.Restart();
    DnsDatagram? inlineResult = await ProcessQuery(inlineApp, new string('a', 26) + "-");
    queryTime.Stop();
    if ((inlineResult is not null) || (queryTime.Elapsed > TimeSpan.FromMilliseconds(500)))
        throw new InvalidOperationException($"Repeated inline regexes delayed a single query for {queryTime.Elapsed}.");

    Console.WriteLine("[PASS] Duplicate inline regex entries do not multiply a timeout.");
}

static Regex GetAdBlockRegex(IReadOnlyList<object> rules, string domain)
{
    foreach (object rule in rules)
    {
        if ((string?)rule.GetType().GetProperty("Domain")?.GetValue(rule) != domain)
            continue;

        FieldInfo regexField = rule.GetType().GetField("_regex", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The AdBlock rule regex field was not found.");
        return (Regex?)regexField.GetValue(rule)
            ?? throw new InvalidOperationException($"The AdBlock rule '{domain}' did not contain a regex.");
    }

    throw new InvalidOperationException($"The AdBlock rule '{domain}' was not found.");
}

public class FakeDnsServerProxy : DispatchProxy
{
    public static string AppFolderPath { get; set; } = string.Empty;
    public ConcurrentQueue<string> LogMessages { get; } = new();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
            throw new InvalidOperationException("The DNS server proxy received a call without a target method.");

        if (targetMethod.Name == "get_ApplicationFolder")
            return AppFolderPath;

        if (targetMethod.Name == "get_ServerDomain")
            return "example.com";

        if (targetMethod.Name == "get_ResponsiblePerson")
            return new MailAddress("admin@example.com");

        if (targetMethod.Name == "get_UdpPayloadSize")
            return (ushort)1232;

        if (targetMethod.Name == "WriteLog")
        {
            string message = string.Join(" ", args?.Select(value => value?.ToString()) ?? []);
            LogMessages.Enqueue(message);
            return null;
        }

        Type returnType = targetMethod.ReturnType;
        if (returnType == typeof(void))
            return null;

        if (returnType == typeof(Task))
            return Task.CompletedTask;

        if (returnType.IsGenericType && (returnType.GetGenericTypeDefinition() == typeof(Task<>)))
        {
            Type resultType = returnType.GetGenericArguments()[0];
            object? result = resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(resultType)
                .Invoke(null, new[] { result });
        }

        return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}
