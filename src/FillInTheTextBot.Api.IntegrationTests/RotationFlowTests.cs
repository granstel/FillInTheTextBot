using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FillInTheTextBot.Messengers.Yandex;
using FillInTheTextBot.Models;
using FillInTheTextBot.Services.Configuration;
using FillInTheTextBot.Services.Rotation;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FillInTheTextBot.Api.IntegrationTests;

/// <summary>
/// Ротация на боевом агенте: истории и правила берутся из файлов репозитория вместо GitHub.
/// </summary>
[TestFixture]
public class RotationFlowTests
{
    private const string AnotherStory = "давай другую историю";
    private const int RedisPort = 6379;
    private const string WebhookSecret = "synthetic-rotation-webhook";

    private EmulatorFixture _emulator = null!;
    private IContainer _redis = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _yandexPath = null!;
    private RotationHttpHandler _rotationHandler = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        var dialogflowPath = Path.Combine(GetSolutionRoot(), "Dialogflow");
        var agentPath = Path.Combine(dialogflowPath, "FillInTheTextBot-eu");

        _emulator = new EmulatorFixture();
        await _emulator.StartAsync(agentPath);

        _redis = new ContainerBuilder(Environment.GetEnvironmentVariable("REDIS_TEST_IMAGE") ?? "redis:alpine")
            .WithPortBinding(RedisPort, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
            .Build();

        await _redis.StartAsync();

        var files = Directory.GetFiles(Path.Combine(agentPath, "intents"));
        var tree = new { tree = files.Select(file => new { path = Path.GetFileName(file), type = "blob" }) };
        var rules = JsonNode.Parse(File.ReadAllText(Path.Combine(dialogflowPath, "rotation.json")))!.AsObject();
        rules["campaigns"] = new JsonArray();
        _rotationHandler = new RotationHttpHandler(tree, rules);
        var source = new GitHubRotationSource(new HttpClient(_rotationHandler), new RotationConfiguration
        {
            StoriesUrl = "https://rotation.test/stories",
            RulesUrl = "https://rotation.test/rules"
        });

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("AppConfiguration:Dialogflow:0:ScopeId", "emulator");
            builder.UseSetting("AppConfiguration:Dialogflow:0:ProjectId", "fillinthetextbot-test");
            builder.UseSetting("AppConfiguration:Dialogflow:0:EmulatorEndpoint", _emulator.Endpoint);
            builder.UseSetting("AppConfiguration:Redis:ConnectionString", $"localhost:{_redis.GetMappedPublicPort(RedisPort)}");
            builder.UseSetting("AppConfiguration:Tracing:Port", "0");
            builder.UseSetting("AppConfiguration:Shutdown:DrainDelaySeconds", "0");
            builder.UseSetting("AppConfiguration:Rotation:GitHubWebhookSecret", WebhookSecret);
            builder.UseSetting("Logging:LogLevel:Default", "Warning");

            builder.ConfigureTestServices(services => services.AddSingleton<IRotationSource>(source));
        });

        _client = _factory.CreateClient();

        var incomingToken = _factory.Services.GetRequiredService<YandexConfiguration>().IncomingToken;

        _yandexPath = string.IsNullOrEmpty(incomingToken)
            ? "/yandex"
            : $"/yandex/{Uri.EscapeDataString(incomingToken)}";

        await WaitForRotationAsync(_factory.Services.GetRequiredService<RotationStore>());
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        _client?.Dispose();

        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }

        if (_emulator is not null)
        {
            await _emulator.DisposeAsync();
        }
    }

    [Test]
    public async Task NewUser_CompletesStory_NextStoryOfFirstCycle()
    {
        var user = new YandexUser();

        await user.SayAsync(this, string.Empty);


        var first = await user.SayAsync(this, AnotherStory);
        var completed = await user.FillStoryAsync(this);
        var second = await user.SayAsync(this, AnotherStory);


        Assert.That(first.Current, Is.EqualTo(0), "Первый круг начинается с первой истории firstCycle");
        Assert.That(completed.IsDone(0), Is.True);
        Assert.That(completed.Current, Is.Null);
        Assert.That(second.Current, Is.EqualTo(37), "Следом — вторая история firstCycle");
    }

    [Test]
    public async Task UserAbandonsStory_ClosedAndNextIssued()
    {
        var user = new YandexUser();

        await user.SayAsync(this, string.Empty);
        await user.SayAsync(this, AnotherStory);


        var next = await user.SayAsync(this, AnotherStory);


        Assert.That(next.IsDone(0), Is.True, "Брошенная история закрыта на круг");
        Assert.That(next.Current, Is.EqualTo(37));
    }

    [Test]
    public async Task RotationWebhook_ValidPush_RefreshesInBackgroundDuringConversation()
    {
        var store = _factory.Services.GetRequiredService<RotationStore>();
        var previous = store.Snapshot;
        RotationSnapshot? firstApplied = null;
        var gate = _rotationHandler.BlockNextRefresh();
        RefreshGate? nextGate = null;

        try
        {
            using var response = await SendWebhookAsync("push", """{"ref":"refs/heads/master","deleted":false}""")
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            nextGate = _rotationHandler.BlockNextRefresh();
            var requests = _rotationHandler.StoryRequests;
            using var second = await SendWebhookAsync("push", """{"ref":"refs/heads/master"}""");
            using var third = await SendWebhookAsync("push", """{"ref":"refs/heads/master"}""");
            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(third.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(_rotationHandler.StoryRequests, Is.EqualTo(requests));

            var user = new YandexUser();
            await user.SayAsync(this, string.Empty).WaitAsync(TimeSpan.FromSeconds(10));
            var story = await user.SayAsync(this, AnotherStory).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(story.Current, Is.EqualTo(0));
            Assert.That(store.Snapshot, Is.SameAs(previous));
            gate.Release.TrySetResult();
            await nextGate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(_rotationHandler.StoryRequests, Is.EqualTo(requests + 1));
            firstApplied = store.Snapshot;
            Assert.That(firstApplied, Is.Not.SameAs(previous));
        }
        finally
        {
            gate.Release.TrySetResult();
            nextGate?.Release.TrySetResult();
        }

        for (var attempt = 0; attempt < 100 && ReferenceEquals(store.Snapshot, firstApplied); attempt++)
        {
            await Task.Delay(100);
        }
        Assert.That(store.Snapshot, Is.Not.SameAs(firstApplied));
    }

    [TestCase("push", """{"ref":"refs/heads/master"}""", false, HttpStatusCode.Unauthorized)]
    [TestCase("push", "{", true, HttpStatusCode.BadRequest)]
    [TestCase("push", """{"ref":"refs/heads/feature"}""", true, HttpStatusCode.NoContent)]
    [TestCase("push", """{"ref":"refs/heads/master","deleted":true}""", true, HttpStatusCode.NoContent)]
    [TestCase("ping", "{}", true, HttpStatusCode.NoContent)]
    public async Task RotationWebhook_IgnoresUnauthorizedOrUnrelatedEvents(string eventName, string payload,
        bool validSignature, HttpStatusCode status)
    {
        using var response = await SendWebhookAsync(eventName, payload, validSignature);
        Assert.That(response.StatusCode, Is.EqualTo(status));
    }

    private async Task<HttpResponseMessage> SendWebhookAsync(string eventName, string payload, bool validSignature = true)
    {
        var secret = validSignature ? WebhookSecret : "wrong-synthetic-secret";
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/rotation/refresh")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-GitHub-Event", eventName);
        request.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexStringLower(signature));
        return await _client.SendAsync(request);
    }

    private async Task<JsonNode> PostYandexAsync(object payload)
    {
        var response = await _client.PostAsync(_yandexPath, JsonContent.Create(payload));

        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

        return JsonNode.Parse(body)!;
    }

    private static async Task WaitForRotationAsync(RotationStore store)
    {
        for (var attempt = 0; attempt < 100 && store.Snapshot is null; attempt++)
        {
            await Task.Delay(100);
        }

        Assert.That(store.Snapshot, Is.Not.Null);
    }

    private static string GetSolutionRoot()
    {
        var directory = TestContext.CurrentContext.TestDirectory;

        while (directory is not null && !File.Exists(Path.Combine(directory, "src", "FillInTheTextBot.slnx")))
        {
            directory = Directory.GetParent(directory)?.FullName;
        }

        return directory ?? throw new InvalidOperationException("Не найден корень репозитория");
    }

    /// <summary>Пользователь Яндекса с сохраняемым между запросами user_state.</summary>
    private sealed class YandexUser
    {
        private readonly string _userId = Guid.NewGuid().ToString("N");
        private readonly string _sessionId = Guid.NewGuid().ToString("N");
        private readonly JsonObject _userState = new();

        private bool _isNewSession = true;

        public async Task<RotationState> SayAsync(RotationFlowTests tests, string command)
        {
            var payload = new
            {
                meta = new { locale = "ru-RU", timezone = "UTC", client_id = "integration-tests" },
                session = new
                {
                    message_id = 0,
                    session_id = _sessionId,
                    skill_id = "integration-tests",
                    user_id = _userId,
                    @new = _isNewSession
                },
                request = new
                {
                    command,
                    original_utterance = command,
                    type = "SimpleUtterance",
                    markup = new { dangerous_context = false },
                    nlu = new { tokens = Array.Empty<string>(), entities = Array.Empty<object>() }
                },
                state = new { session = new { }, user = _userState },
                version = "1.0"
            };

            _isNewSession = false;

            var body = await tests.PostYandexAsync(payload);

            foreach (var (key, value) in body["user_state_update"]!.AsObject())
            {
                _userState[key] = value?.DeepClone();
            }

            var rotationState = RotationState.Parse(_userState[Response.RotationStateStorageKey]?.GetValue<string>());

            return rotationState;
        }

        /// <summary>Отвечает на вопросы истории, пока она не будет дособрана.</summary>
        public async Task<RotationState> FillStoryAsync(RotationFlowTests tests)
        {
            for (var answer = 0; answer < 30; answer++)
            {
                var state = await SayAsync(tests, "кот");

                if (state.Current is null)
                {
                    return state;
                }
            }

            throw new InvalidOperationException("История не дособрана за 30 ответов");
        }
    }

    private sealed class RotationHttpHandler(object tree, JsonObject rules) : HttpMessageHandler
    {
        private RefreshGate? _nextRefresh;
        private int _storyRequests;

        public int StoryRequests => Volatile.Read(ref _storyRequests);

        public RefreshGate BlockNextRefresh()
        {
            var gate = new RefreshGate();
            Interlocked.Exchange(ref _nextRefresh, gate);
            return gate;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/stories")
            {
                Interlocked.Increment(ref _storyRequests);
                if (Interlocked.Exchange(ref _nextRefresh, null) is { } gate)
                {
                    gate.Started.TrySetResult();
                    await gate.Release.Task.WaitAsync(cancellationToken);
                }
            }

            var content = request.RequestUri?.AbsolutePath switch
            {
                "/stories" => JsonContent.Create(tree),
                "/rules" => JsonContent.Create(rules),
                _ => throw new InvalidOperationException(request.RequestUri?.ToString())
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class RefreshGate
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
