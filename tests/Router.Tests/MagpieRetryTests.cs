using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Router.Contracts.Domain;
using Router.Contracts.Host;
using Router.Contracts.Pipeline;
using Router.Contracts.Plugins;
using Router.Host.Plugins;
using Router.Host.Plugins.Magpie;
using Router.Infrastructure;
using Router.Infrastructure.Persistence;
using Router.Infrastructure.Services;

namespace Router.Tests;

[TestClass]
public sealed class MagpieRetryTests
{
    [TestMethod]
    public void RateLimitUsesRetryAfterForModelScopedCooldownOnly()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new(TimeSpan.FromSeconds(120));

        var action = MagpiePlatformTerminal.ClassifyResponse(response, now);

        action.Decision.FailureKind.Should().Be(PluginFailureKind.Upstream);
        action.Decision.Retry.Should().Be(PluginRetryAction.NextAttempt);
        action.Decision.AccountAction.Should().Be(PluginAccountAction.None);
        action.Decision.ReasonCode.Should().Be("magpie_rate_limited");
        action.ModelCooldown.Should().Be(TimeSpan.FromMinutes(2));
        action.Decision.Invoking(decision => decision.Validate()).Should().NotThrow();
    }

    [TestMethod]
    public void RetryAfterIsParsedAndClamped()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using (var missing = new HttpResponseMessage(HttpStatusCode.TooManyRequests))
            MagpiePlatformTerminal.ClassifyResponse(missing, now).ModelCooldown.Should().Be(TimeSpan.FromMinutes(5));
        using (var date = new HttpResponseMessage(HttpStatusCode.TooManyRequests))
        {
            date.Headers.RetryAfter = new(now.AddMinutes(10));
            MagpiePlatformTerminal.ClassifyResponse(date, now).ModelCooldown.Should().Be(TimeSpan.FromMinutes(10));
        }
        using (var past = new HttpResponseMessage(HttpStatusCode.TooManyRequests))
        {
            past.Headers.RetryAfter = new(now.AddMinutes(-1));
            MagpiePlatformTerminal.ClassifyResponse(past, now).ModelCooldown.Should().Be(TimeSpan.FromMinutes(5));
        }
        using (var huge = new HttpResponseMessage(HttpStatusCode.TooManyRequests))
        {
            huge.Headers.RetryAfter = new(TimeSpan.FromDays(60));
            MagpiePlatformTerminal.ClassifyResponse(huge, now).ModelCooldown.Should().Be(TimeSpan.FromDays(30));
        }
        using (var tiny = new HttpResponseMessage(HttpStatusCode.TooManyRequests))
        {
            tiny.Headers.RetryAfter = new(TimeSpan.FromMilliseconds(100));
            MagpiePlatformTerminal.ClassifyResponse(tiny, now).ModelCooldown.Should().Be(TimeSpan.FromSeconds(1));
        }
    }

    [TestMethod]
    public void AuthenticationAndForbiddenResponsesCooldownOnlyTheSelectedModel()
    {
        var now = DateTimeOffset.UtcNow;
        using (var unauthorized = new HttpResponseMessage(HttpStatusCode.Unauthorized))
        {
            var action = MagpiePlatformTerminal.ClassifyResponse(unauthorized, now);
            action.Decision.FailureKind.Should().Be(PluginFailureKind.InvalidCredential);
            action.Decision.Retry.Should().Be(PluginRetryAction.NextAttempt);
            action.Decision.AccountAction.Should().Be(PluginAccountAction.None);
            action.ModelCooldown.Should().Be(TimeSpan.FromMinutes(5));
        }
        using (var kept = new HttpResponseMessage(HttpStatusCode.Unauthorized))
        {
            kept.Headers.TryAddWithoutValidation("x-magpie-sign-in", "kept");
            var action = MagpiePlatformTerminal.ClassifyResponse(kept, now);
            action.Decision.Retry.Should().Be(PluginRetryAction.NextAttempt);
            action.Decision.AccountAction.Should().Be(PluginAccountAction.None);
            action.ModelCooldown.Should().BeNull();
        }
        using (var forbidden = new HttpResponseMessage(HttpStatusCode.Forbidden))
        {
            var action = MagpiePlatformTerminal.ClassifyResponse(forbidden, now);
            action.Decision.FailureKind.Should().Be(PluginFailureKind.Upstream);
            action.Decision.Retry.Should().Be(PluginRetryAction.NextAttempt);
            action.Decision.AccountAction.Should().Be(PluginAccountAction.None);
            action.ModelCooldown.Should().Be(TimeSpan.FromMinutes(5));
        }
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest, PluginRetryAction.None, false)]
    [DataRow(HttpStatusCode.RequestTimeout, PluginRetryAction.NextAttempt, false)]
    [DataRow((HttpStatusCode)425, PluginRetryAction.NextAttempt, false)]
    [DataRow(HttpStatusCode.InternalServerError, PluginRetryAction.NextAttempt, false)]
    [DataRow(HttpStatusCode.ServiceUnavailable, PluginRetryAction.NextAttempt, false)]
    public void TransientStatusesRetryWithoutCoolingTheModel(
        HttpStatusCode status,
        PluginRetryAction retry,
        bool expectedModelCooldown)
    {
        using var response = new HttpResponseMessage(status);
        var action = MagpiePlatformTerminal.ClassifyResponse(response, DateTimeOffset.UtcNow);
        action.Decision.Retry.Should().Be(retry);
        action.Decision.AccountAction.Should().Be(PluginAccountAction.None);
        action.ModelCooldown.HasValue.Should().Be(expectedModelCooldown);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest)]
    [DataRow(HttpStatusCode.RequestEntityTooLarge)]
    [DataRow(HttpStatusCode.UnsupportedMediaType)]
    [DataRow(HttpStatusCode.UnprocessableEntity)]
    public void ClientInputStatusesDoNotRetryOrPenalizeResources(HttpStatusCode status)
    {
        using var response = new HttpResponseMessage(status);
        var action = MagpiePlatformTerminal.ClassifyResponse(response, DateTimeOffset.UtcNow);
        action.Decision.Retry.Should().Be(PluginRetryAction.None);
        action.Decision.AccountAction.Should().Be(PluginAccountAction.None);
        action.Decision.ProxyAction.Should().Be(PluginProxyAction.None);
        action.ModelCooldown.Should().BeNull();
    }

    [TestMethod]
    public async Task RateLimitedModelSwitchesAccountWithoutMakingAccountUnavailable()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "test-data", $"magpie-model-cooldown-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var database = new SqlSugarDatabase(
            Options.Create(new DatabaseOptions { Path = path }),
            NullLogger<SqlSugarDatabase>.Instance);
        try
        {
            LogDatabaseTestHelper.Initializer(database).Initialize();
            var shared = new Mock<ISharedKeyValueStore>();
            shared.SetupGet(store => store.IsConfigured).Returns(false);
            shared.Setup(store => store.GetExpiryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTimeOffset?)null);
            var accounts = new AccountService(database, shared.Object);
            await accounts.SaveAsync(Account("b"));
            await Task.Delay(5);
            await accounts.SaveAsync(Account("a"));
            var ordered = await accounts.QueryCandidatesAsync(
                "magpie-test", "workbuddy", false, DateTimeOffset.UtcNow, 1, 100, CancellationToken.None);
            ordered.Select(account => account.Id).Should().Equal("a", "b");

            var cooldowns = new PluginModelCooldownStore(shared.Object, NullLogger<PluginModelCooldownStore>.Instance);
            var seen = new List<(string Account, string Model)>();
            var terminal = new ModelCooldownTerminal(async context =>
            {
                seen.Add((context.Account.Id, context.Request.Model));
                if (context.Account.Id == "a" && context.Request.Model == "m1")
                {
                    using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    response.Headers.RetryAfter = new(TimeSpan.FromSeconds(90));
                    return await MagpiePlatformTerminal.ReadResponseAsync(
                        response, context, TimeSpan.FromMinutes(1), cooldowns, collectStream: false);
                }
                return new PluginInvocationResult(
                    new AdapterResponse { StatusCode = 200, Completion = new(context.Request.Model, "ok") },
                    new PluginAttemptDecision { FailureKind = PluginFailureKind.None, ReasonCode = "success" }.ToResult(200));
            });
            var policies = new PluginPolicyRegistry();
            policies.Set("magpie-test", "workbuddy", PluginProxyPolicy.Default, new(null, null, null));
            var http = new Mock<IProxyHttpClientFactory>();
            http.Setup(factory => factory.CreateDirectClient("upstream")).Returns(() => new HttpClient());
            using var resilience = new PluginResiliencePipelines();
            var executor = new PluginAttemptExecutor(
                accounts, Mock.Of<IProxyStore>(), Mock.Of<IProxySubscriptionService>(), new ResourceLeaseManager(),
                Mock.Of<IProxyPolicyStore>(), shared.Object, http.Object, policies, Mock.Of<IModelMetadataCatalog>(),
                Mock.Of<IPluginLogSink>(), NullLogger<PluginAttemptExecutor>.Instance, resilience,
                Options.Create(new PluginExecutionOptions()), cooldowns);

            var first = await executor.ExecuteAsync(
                "magpie-test", "workbuddy", terminal, new AdapterRequest { Model = "m1" }, "trace-1", null);
            first.Response.IsSuccess.Should().BeTrue();
            seen.Should().Equal(("a", "m1"), ("b", "m1"));

            var stored = await accounts.GetAsync("magpie-test", "a");
            stored.Should().NotBeNull();
            stored!.Status.State.Should().Be(ResourceState.Active);
            stored.Status.CooldownUntil.Should().BeNull();
            var expiries = await cooldowns.GetExpiriesAsync(
                "magpie-test", "workbuddy", "m1", ["a"], CancellationToken.None);
            expiries.Single().Should().BeAfter(DateTimeOffset.UtcNow.AddSeconds(80));

            seen.Clear();
            var second = await executor.ExecuteAsync(
                "magpie-test", "workbuddy", terminal, new AdapterRequest { Model = "m2" }, "trace-2", null);
            second.Response.IsSuccess.Should().BeTrue();
            seen.Should().Equal(("a", "m2"));
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task RateLimitedModelSwitchesAccountThroughTrackedTerminal()
    {
        var accounts = new Mock<IAccountService>();
        accounts.Setup(service => service.QueryAsync(It.IsAny<AccountQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AccountQuery query, CancellationToken _) =>
                new PagedResult<Account>([Account("a"), Account("b")], query.Page, query.PageSize, 2));
        var shared = new Mock<ISharedKeyValueStore>();
        shared.SetupGet(store => store.IsConfigured).Returns(false);
        var cooldowns = new PluginModelCooldownStore(shared.Object, NullLogger<PluginModelCooldownStore>.Instance);
        var seen = new List<(string Account, string Model)>();
        var inner = new ModelCooldownTerminal(async context =>
        {
            seen.Add((context.Account.Id, context.Request.Model));
            if (context.Account.Id == "a" && context.Request.Model == "m1")
            {
                using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new(TimeSpan.FromSeconds(90));
                return await MagpiePlatformTerminal.ReadResponseAsync(
                    response, context, TimeSpan.FromMinutes(1), cooldowns, collectStream: false);
            }
            return new PluginInvocationResult(
                new AdapterResponse { StatusCode = 200, Completion = new(context.Request.Model, "ok") },
                new PluginAttemptDecision { FailureKind = PluginFailureKind.None, ReasonCode = "success" }.ToResult(200));
        });
        var tracked = WrapTerminal(inner);
        ((IPluginModelCooldownTerminal)tracked).SupportsModelCooldown.Should().BeTrue();
        var policies = new PluginPolicyRegistry();
        policies.Set("magpie-test", "workbuddy", PluginProxyPolicy.Default, new(null, null, null));
        var http = new Mock<IProxyHttpClientFactory>();
        http.Setup(factory => factory.CreateDirectClient("upstream")).Returns(() => new HttpClient());
        using var resilience = new PluginResiliencePipelines();
        var executor = new PluginAttemptExecutor(
            accounts.Object, Mock.Of<IProxyStore>(), Mock.Of<IProxySubscriptionService>(), new ResourceLeaseManager(),
            Mock.Of<IProxyPolicyStore>(), shared.Object, http.Object, policies, Mock.Of<IModelMetadataCatalog>(),
            Mock.Of<IPluginLogSink>(), NullLogger<PluginAttemptExecutor>.Instance, resilience,
            Options.Create(new PluginExecutionOptions()), cooldowns);

        var result = await executor.ExecuteAsync(
            "magpie-test", "workbuddy", tracked, new AdapterRequest { Model = "m1" }, "trace-tracked", null);

        result.Response.IsSuccess.Should().BeTrue();
        seen.Should().Equal(("a", "m1"), ("b", "m1"));
    }

    [TestMethod]
    public void TrackedTerminalDoesNotClaimModelCooldownForOrdinaryPlugins()
    {
        var tracked = WrapTerminal(Mock.Of<IPlatformTerminal>());

        ((IPluginModelCooldownTerminal)tracked).SupportsModelCooldown.Should().BeFalse();
    }

    [TestMethod]
    public async Task SingleAccountRateLimitReturnsOriginalUpstreamFailure()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "test-data", $"magpie-single-cooldown-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var database = new SqlSugarDatabase(
            Options.Create(new DatabaseOptions { Path = path }),
            NullLogger<SqlSugarDatabase>.Instance);
        try
        {
            LogDatabaseTestHelper.Initializer(database).Initialize();
            var shared = new Mock<ISharedKeyValueStore>();
            shared.SetupGet(store => store.IsConfigured).Returns(false);
            var accounts = new AccountService(database, shared.Object);
            await accounts.SaveAsync(Account("only"));
            var cooldowns = new PluginModelCooldownStore(shared.Object, NullLogger<PluginModelCooldownStore>.Instance);
            var invocations = 0;
            var terminal = new ModelCooldownTerminal(async context =>
            {
                invocations++;
                using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new(TimeSpan.FromMinutes(3));
                response.Content = new StringContent("upstream rate limit");
                return await MagpiePlatformTerminal.ReadResponseAsync(
                    response, context, TimeSpan.FromMinutes(1), cooldowns, collectStream: false);
            });
            var policies = new PluginPolicyRegistry();
            policies.Set("magpie-test", "workbuddy", PluginProxyPolicy.Default, new(null, null, null));
            var http = new Mock<IProxyHttpClientFactory>();
            http.Setup(factory => factory.CreateDirectClient("upstream")).Returns(() => new HttpClient());
            using var resilience = new PluginResiliencePipelines();
            var executor = new PluginAttemptExecutor(
                accounts, Mock.Of<IProxyStore>(), Mock.Of<IProxySubscriptionService>(), new ResourceLeaseManager(),
                Mock.Of<IProxyPolicyStore>(), shared.Object, http.Object, policies, Mock.Of<IModelMetadataCatalog>(),
                Mock.Of<IPluginLogSink>(), NullLogger<PluginAttemptExecutor>.Instance, resilience,
                Options.Create(new PluginExecutionOptions()), cooldowns);

            var result = await executor.ExecuteMappedAsync(
                "magpie-test", "workbuddy", terminal, new AdapterRequest { Model = "m1" }, "trace-single", null,
                35, TimeSpan.FromSeconds(10));

            invocations.Should().Be(1);
            result.Response.StatusCode.Should().Be(429);
            result.Response.RawContent.Should().Equal("upstream rate limit"u8.ToArray());
            result.Response.ContentType.Should().Be("text/plain; charset=utf-8");
            result.Attempt.Decision!.ReasonCode.Should().Be("magpie_rate_limited");
            result.Attempt.Decision.Retry.Should().Be(PluginRetryAction.NextAttempt);
            result.AttemptDetails.Should().ContainSingle();
            typeof(MagpiePlatformTerminal).Should().Implement<IPluginModelCooldownTerminal>();
            new PluginBuilder().BuiltProxyPolicy.MaxAttempts.Should().Be(3);
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task AllRateLimitedAccountsReturnTheLastUpstreamFailure()
    {
        var accounts = new Mock<IAccountService>();
        accounts.Setup(service => service.QueryAsync(It.IsAny<AccountQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AccountQuery query, CancellationToken _) =>
                new PagedResult<Account>([Account("a"), Account("b")], query.Page, query.PageSize, 2));
        var shared = new Mock<ISharedKeyValueStore>();
        shared.SetupGet(store => store.IsConfigured).Returns(false);
        var cooldowns = new PluginModelCooldownStore(shared.Object, NullLogger<PluginModelCooldownStore>.Instance);
        var seen = new List<string>();
        var terminal = new ModelCooldownTerminal(async context =>
        {
            seen.Add(context.Account.Id);
            using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Content = new StringContent("limited " + context.Account.Id);
            return await MagpiePlatformTerminal.ReadResponseAsync(
                response, context, TimeSpan.FromMinutes(1), cooldowns, collectStream: false);
        });
        var http = new Mock<IProxyHttpClientFactory>();
        http.Setup(factory => factory.CreateDirectClient("upstream")).Returns(() => new HttpClient());
        using var resilience = new PluginResiliencePipelines();
        var executor = new PluginAttemptExecutor(
            accounts.Object, Mock.Of<IProxyStore>(), Mock.Of<IProxySubscriptionService>(), new ResourceLeaseManager(),
            Mock.Of<IProxyPolicyStore>(), shared.Object, http.Object, new PluginPolicyRegistry(),
            Mock.Of<IModelMetadataCatalog>(), Mock.Of<IPluginLogSink>(), NullLogger<PluginAttemptExecutor>.Instance,
            resilience, Options.Create(new PluginExecutionOptions()), cooldowns);

        var result = await executor.ExecuteAsync(
            "magpie-test", "workbuddy", terminal, new AdapterRequest { Model = "m1" }, "trace-all-limited", null);

        seen.Should().Equal("a", "b");
        result.Response.StatusCode.Should().Be(429);
        result.Response.RawContent.Should().Equal("limited b"u8.ToArray());
        result.Attempt.Decision!.Retry.Should().Be(PluginRetryAction.NextAttempt);
        var expiries = await cooldowns.GetExpiriesAsync(
            "magpie-test", "workbuddy", "m1", ["a", "b"], CancellationToken.None);
        expiries.Should().OnlyContain(expiry => expiry > DateTimeOffset.UtcNow);
    }

    private static Account Account(string id) => new()
    {
        Id = id,
        PluginKey = "magpie-test",
        Platform = "workbuddy",
        Credential = new ApiKeyCredential("test")
    };

    private static IPlatformTerminal WrapTerminal(IPlatformTerminal terminal)
    {
        var type = typeof(PluginCatalog).GetNestedType("TrackedTerminal", System.Reflection.BindingFlags.NonPublic)!;
        return (IPlatformTerminal)Activator.CreateInstance(
            type, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            binder: null, args: [terminal, Array.Empty<ScheduledTaskRegistration>()], culture: null)!;
    }

    private sealed class ModelCooldownTerminal(
        Func<PluginAttemptContext, Task<PluginInvocationResult>> invoke) : IPlatformTerminal, IPluginModelCooldownTerminal
    {
        public Task<PluginInvocationResult> InvokeAsync(PluginAttemptContext context) => invoke(context);
        public Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(ModelQueryContext context, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ModelDescriptor>>([]);
        public Task<CredentialValidationResult> ValidateCredentialAsync(Credential credential, CancellationToken cancellationToken)
            => Task.FromResult(new CredentialValidationResult(true));
    }
}
