using System.Linq.Expressions;
using System.Reflection;
using FluentAssertions;
using Flurl.Http;
using Flurl.Http.Testing;
using Umbraco.Commerce.Common;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Api;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.PaymentProviders;
using Umbraco.Commerce.Core.Services;
using Umbraco.Commerce.PaymentProviders.Api;
using Umbraco.Commerce.PaymentProviders.Api.Models;

namespace Umbraco.Commerce.PaymentProviders.Nets.UnitTests
{
    // Makes sure no spec in this project can reach a real host. HttpTest answers the specs that use it;
    // any Flurl client created outside HttpTest gets this handler, which never forwards the request.
    internal static class NoNetworkGuard
    {
#pragma warning disable CA2255 // ModuleInitializer is the only way to install the guard before any spec runs
        [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
        internal static void Install() => FlurlHttp.Clients.WithDefaults(b => b.AddMiddleware(() => new Handler()));

        private sealed class Handler : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException($"A spec tried to call {request.RequestUri} outside Flurl's HttpTest");
            }
        }
    }

    // Feature: Terminate the old Nets Easy payment when a started payment is reset or checkout restarts.
    // Requests are intercepted by Flurl's HttpTest, so nothing leaves the process.
    public sealed class NetsEasyCloseOpenPaymentTests : IDisposable
    {
        private const string OldPaymentId = "pay_old";
        private const string OrderNumber = "ORDER-1";
        private const string TestHost = "https://test.api.dibspayment.eu";
        private const string LiveHost = "https://api.dibspayment.eu";
        // UriBuilder, which the provider uses to add the language, writes the default port out.
        private const string NewFormUrl = "https://pay.nets.test:443/new";
        private const string TerminateUrl = TestHost + "/v1/payments/" + OldPaymentId + "/terminate";

        private readonly HttpTest _http = new();
        private readonly ILogger<NetsEasyOneTimePaymentProvider> _loggerProxy = DispatchProxy.Create<ILogger<NetsEasyOneTimePaymentProvider>, CapturingLogger>();

        private CapturingLogger Logger => (CapturingLogger)(object)_loggerProxy;

        public void Dispose()
        {
            _http.Dispose();
            GC.SuppressFinalize(this);
        }

        // Scenario: a started payment is reset
        [Fact]
        public async Task Given_An_Old_Payment_When_Closing_Then_Nets_Is_Asked_To_Terminate_That_Payment()
        {
            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            // asserts
            _http.ShouldHaveCalled(TerminateUrl).WithVerb(HttpMethod.Put).Times(1);
            _http.CallLog.Should().ContainSingle();
        }

        [Fact]
        public async Task Given_Test_Settings_When_Closing_Then_The_Test_Host_And_Test_Secret_Key_Are_Used()
        {
            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            // asserts
            _http.ShouldHaveCalled(TerminateUrl).WithHeader("Authorization", "test-key").Times(1);
        }

        [Fact]
        public async Task Given_Live_Settings_When_Closing_Then_The_Live_Host_And_Live_Secret_Key_Are_Used()
        {
            // preparation
            NetsEasyOneTimeSettings settings = NewSettings();
            settings.TestMode = false;

            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId, settings));

            // asserts
            _http.ShouldHaveCalled(LiveHost + "/v1/payments/" + OldPaymentId + "/terminate").WithHeader("Authorization", "live-key").Times(1);
        }

        [Fact]
        public async Task Given_A_Cancelled_Token_When_Closing_Then_The_Token_Reaches_The_Nets_Call()
        {
            // preparation
            // Flurl's HttpTest ignores tokens, so step out of it. Outside HttpTest the client goes through
            // NoNetworkGuard, which throws OperationCanceledException for a cancelled token and fails the call
            // with another exception otherwise, so a dropped token fails the spec instead of reaching Nexi.
            _http.Dispose();
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            // execution
            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId), cts.Token);

            // asserts
            (await act.Should().ThrowAsync<Exception>()).Where(e => HasInner<OperationCanceledException>(e));
        }

        // The payment id is stored on the order, so it is treated as a single path segment, whatever it contains.
        [Theory]
        [InlineData("a/b")]
        [InlineData("../x")]
        [InlineData("x?y=z")]
        [InlineData("x#y")]
        public async Task Given_A_Payment_Id_With_Special_Characters_When_Closing_Then_The_Request_Stays_Under_The_Payments_Path(string paymentId)
        {
            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(paymentId));

            // asserts
            FlurlCall call = _http.CallLog.Should().ContainSingle().Subject;
            call.Request.Verb.Should().Be(HttpMethod.Put);
            string path = call.HttpRequestMessage.RequestUri!.AbsolutePath;
            path.Should().StartWith("/v1/payments/").And.EndWith("/terminate");
            path["/v1/payments/".Length..^"/terminate".Length].Should().NotBeEmpty().And.NotContain("/");
            call.HttpRequestMessage.RequestUri.Query.Should().BeEmpty();
            call.HttpRequestMessage.RequestUri.Host.Should().Be(new Uri(TestHost).Host);
        }

        [Theory]
        [InlineData(".")]
        [InlineData("..")]
        public async Task Given_A_Dot_Segment_As_Payment_Id_When_Closing_Then_No_Http_Call_Is_Made(string paymentId)
        {
            // execution
            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(paymentId));

            // asserts
            await act.Should().ThrowAsync<ArgumentException>();
            _http.CallLog.Should().BeEmpty();
        }

        [Theory]
        [InlineData("")]
        [InlineData("  ")]
        [InlineData(".")]
        [InlineData("..")]
        public async Task Given_A_Blank_Or_Dot_Segment_Payment_Id_When_Terminating_Then_The_Client_Refuses_It_Without_A_Request(string paymentId)
        {
            // execution
            Func<Task> act = () => new NetsEasyClient(new NetsEasyClientConfig { BaseUrl = TestHost, Authorization = "k" }).TerminatePaymentAsync(paymentId);

            // asserts
            await act.Should().ThrowAsync<ArgumentException>();
            _http.CallLog.Should().BeEmpty();
        }

        [Fact]
        public async Task Given_No_Payment_Id_When_Closing_Then_No_Http_Call_Is_Made()
        {
            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(null));

            // asserts
            _http.CallLog.Should().BeEmpty();
        }

        // Scenario: checkout restarts
        [Fact]
        public async Task Given_An_Old_Payment_When_A_New_Form_Is_Built_Then_The_Old_Payment_Is_Terminated_Before_The_New_One_Is_Created()
        {
            // preparation
            QueueSuccessfulFormResponses(terminateStatus: 204);

            // execution
            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            // asserts
            _http.CallLog.Select(c => $"{c.Request.Verb} {c.Request.Url.Path}").Should().Equal(
                $"PUT /v1/payments/{OldPaymentId}/terminate",
                "POST /v1/payments/",
                "GET /v1/payments/pay_new");
        }

        [Fact]
        public async Task Given_An_Old_Payment_When_A_New_Form_Is_Built_Then_The_Terminate_Request_Uses_The_Settings_Credentials()
        {
            // preparation
            QueueSuccessfulFormResponses(terminateStatus: 204);

            // execution
            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            // asserts
            _http.CallLog.Where(c => c.Request.Verb == HttpMethod.Put).Should().ContainSingle()
                .Which.Request.Headers.FirstOrDefault("Authorization").Should().Be("test-key");
        }

        [Fact]
        public async Task Given_No_Old_Payment_When_A_New_Form_Is_Built_Then_Nothing_Is_Terminated()
        {
            // preparation
            QueueSuccessfulFormResponses(terminateStatus: null);

            // execution
            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(null));

            // asserts
            result.Form.Action.Should().Be(NewFormUrl);
            _http.CallLog.Should().NotContain(c => c.Request.Verb == HttpMethod.Put);
        }

        // Scenario: Nets refuses to terminate the old payment
        [Fact]
        public async Task Given_A_Failed_Terminate_When_A_New_Form_Is_Built_Then_A_New_Form_Is_Returned()
        {
            // preparation
            QueueSuccessfulFormResponses(terminateStatus: 500);

            // execution
            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            // asserts
            result.Form.Action.Should().Be(NewFormUrl);
            result.MetaData["netsEasyPaymentId"].Should().Be("pay_new");
            _http.CallLog.Should().HaveCount(3);
        }

        [Fact]
        public async Task Given_A_Failed_Terminate_When_A_New_Form_Is_Built_Then_A_Warning_Names_The_Order_And_Not_The_Payment()
        {
            // preparation
            QueueSuccessfulFormResponses(terminateStatus: 500);

            // execution
            await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            // asserts
            Logger.Entries.Should().ContainSingle(e => e.Method == "Warn" && e.Args.Contains(OrderNumber));
            AssertPaymentIdOnlyLoggedAtDebug();
            Logger.Entries.Should().Contain(e => e.Method == "Debug" && e.Args.Contains(OldPaymentId));
        }

        [Fact]
        public async Task Given_A_Timeout_On_The_Old_Payment_When_A_New_Form_Is_Built_Then_A_Warning_Is_Logged_And_The_Form_Is_Still_Built()
        {
            // preparation
            // HttpClient reports its own timeout as a cancellation while the caller's token is not cancelled.
            _http.SimulateException(new TaskCanceledException("The request timed out"));
            _http.RespondWithJson(new { paymentId = "pay_new" });
            _http.RespondWithJson(new { payment = new { paymentId = "pay_new", checkout = new { url = "https://pay.nets.test/new" } } });

            // execution
            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            // asserts
            result.Form.Action.Should().Be(NewFormUrl);
            _http.CallLog.Should().HaveCount(3);
            Logger.Entries.Should().ContainSingle(e => e.Method == "Warn" && e.Args.Contains(OrderNumber));
            AssertPaymentIdOnlyLoggedAtDebug();
        }

        [Fact]
        public async Task Given_The_Caller_Token_Is_Cancelled_When_A_New_Form_Is_Built_Then_The_Cancellation_Propagates()
        {
            // preparation
            _http.SimulateException(new TaskCanceledException("cancelled"));
            _http.RespondWithJson(new { paymentId = "pay_new" });
            _http.RespondWithJson(new { payment = new { paymentId = "pay_new", checkout = new { url = "https://pay.nets.test/new" } } });
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            // execution
            Func<Task> act = () => NewProvider().GenerateFormAsync(NewContext(OldPaymentId), cts.Token);

            // asserts
            await act.Should().ThrowAsync<Exception>();
            Logger.Entries.Should().NotContain(e => e.Method == "Warn");
            _http.CallLog.Should().NotContain(c => c.Request.Verb == HttpMethod.Post);
        }

        // Scenario: the old payment is already gone (Nets answers 404 when it has no such payment and 409 when it can't be terminated any more)
        [Theory]
        [InlineData(404)]
        [InlineData(409)]
        public async Task Given_A_Payment_Nets_Cannot_Terminate_When_Closing_Then_It_Does_Not_Throw_And_Logs_Information(int status)
        {
            // preparation
            _http.RespondWith(string.Empty, status);

            // execution
            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            // asserts
            await act.Should().NotThrowAsync();
            _http.CallLog.Should().ContainSingle();
            Logger.Entries.Should().ContainSingle(e => e.Method == "Info" && e.Args.Contains(OrderNumber));
            AssertPaymentIdOnlyLoggedAtDebug();
        }

        [Fact]
        public async Task Given_A_Server_Error_When_Closing_Then_The_Failure_Reaches_The_Caller()
        {
            // preparation
            _http.RespondWith(string.Empty, 500);

            // execution
            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldPaymentId));

            // asserts
            (await act.Should().ThrowAsync<FlurlHttpException>()).Which.StatusCode.Should().Be(500);
            _http.CallLog.Should().ContainSingle();
        }

        [Theory]
        [InlineData(404)]
        [InlineData(409)]
        public async Task Given_A_Payment_Nets_Cannot_Terminate_When_A_New_Form_Is_Built_Then_A_Form_Is_Returned_Without_A_Warning(int status)
        {
            // preparation
            QueueSuccessfulFormResponses(terminateStatus: status);

            // execution
            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldPaymentId));

            // asserts
            result.Form.Action.Should().Be(NewFormUrl);
            _http.CallLog.Should().HaveCount(3);
            Logger.Entries.Should().NotContain(e => e.Method == "Warn");
            Logger.Entries.Should().ContainSingle(e => e.Method == "Info" && e.Args.Contains(OrderNumber));
            AssertPaymentIdOnlyLoggedAtDebug();
        }

        // Arguments are compared by equality elsewhere, so check their text here, which covers exceptions and their inner exceptions.
        private void AssertPaymentIdOnlyLoggedAtDebug()
        {
            IEnumerable<string> aboveDebug = Logger.Entries
                .Where(e => e.Method != "Debug")
                .SelectMany(e => e.Args)
                .Select(a => a?.ToString() ?? string.Empty);

            aboveDebug.Should().NotContain(text => text.Contains(OldPaymentId));
        }

        private static bool HasInner<T>(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is T)
                {
                    return true;
                }
            }

            return false;
        }

        private void QueueSuccessfulFormResponses(int? terminateStatus)
        {
            if (terminateStatus.HasValue)
            {
                _http.RespondWith(string.Empty, terminateStatus.Value);
            }

            _http.RespondWithJson(new { paymentId = "pay_new" });
            _http.RespondWithJson(new { payment = new { paymentId = "pay_new", checkout = new { url = "https://pay.nets.test/new" } } });
        }

        private NetsEasyOneTimePaymentProvider NewProvider()
            => new(CreateCommerceContext(), _loggerProxy, null!);

        private static NetsEasyOneTimeSettings NewSettings() => new()
        {
            TestMode = true,
            TestSecretKey = "test-secret-key-test-key",
            LiveSecretKey = "live-secret-key-live-key",
            ContinueUrl = "https://shop.test/continue",
            CancelUrl = "https://shop.test/cancel",
            ErrorUrl = "https://shop.test/error",
        };

        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static T Create<T>(params object?[] args) => (T)Activator.CreateInstance(typeof(T), Flags, null, args, null)!;

        private static void Set(object target, string property, object? value)
            => target.GetType().GetProperty(property, Flags)!.SetValue(target, value);

        // Core's order and context types have internal constructors, so build them by reflection.
        private static PaymentProviderContext<NetsEasyOneTimeSettings> NewContext(string? paymentId, NetsEasyOneTimeSettings? settings = null)
        {
            var state = Create<OrderState>(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true);
            Set(state, nameof(OrderState.OrderNumber), OrderNumber);
            Set(state, nameof(OrderState.ShippingMethodId), Guid.NewGuid());
            Set(state, nameof(OrderState.TransactionAmount), ReadOnlyOrderTransactionAmount.ZeroValue(state.CurrencyId));
            if (paymentId != null)
            {
                state.Properties.Add("netsEasyPaymentId", new PropertyValue(paymentId));
            }

            var order = Create<OrderReadOnly>(state);
            var urls = Create<PaymentProviderUrlsContext>("https://shop.test/continue", "https://shop.test/cancel", "https://shop.test/error", "https://shop.test/callback");
            var baseCtx = Create<PaymentProviderContext>(order, new Dictionary<string, string>(), urls);

            return Create<PaymentProviderContext<NetsEasyOneTimeSettings>>(baseCtx, settings ?? NewSettings());
        }

        private static UmbracoCommerceContext CreateCommerceContext()
        {
            var factory = DispatchProxy.Create<IFactory, FakeFactory>();
            var services = new UmbracoCommerceServiceContext(factory);
            return new UmbracoCommerceContext(new Lazy<UmbracoCommerceServiceContext>(services), null!, null!, null!, null!, null!, null!);
        }

        // Answers the few Core service calls GenerateFormAsync makes before it talks to Nets.
        private class FakeFactory : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                // GetInstance<Lazy<TService>>() -> a Lazy that builds a fake TService on demand.
                Type lazyType = targetMethod!.GetGenericArguments()[0];
                Type serviceType = lazyType.GetGenericArguments()[0];
                object service = typeof(DispatchProxy).GetMethods()
                    .First(m => m.Name == nameof(Create) && m.GetGenericArguments().Length == 2)
                    .MakeGenericMethod(serviceType, typeof(FakeService))
                    .Invoke(null, null)!;
                Delegate factory = Expression.Lambda(typeof(Func<>).MakeGenericType(serviceType), Expression.Constant(service, serviceType)).Compile();
                return Activator.CreateInstance(lazyType, factory);
            }
        }

        private class FakeService : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                object? result = targetMethod!.Name switch
                {
                    "GetCurrencyAsync" => Currency(),
                    "GetShippingMethodAsync" => ShippingMethod(),
                    _ => throw new NotSupportedException(targetMethod.Name),
                };

                Type taskResult = targetMethod.ReturnType.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(taskResult).Invoke(null, [result]);
            }

            private static CurrencyReadOnly Currency()
            {
                var state = Create<CurrencyState>(Guid.NewGuid());
                Set(state, nameof(CurrencyState.Code), "dkk");
                Set(state, nameof(CurrencyState.Name), "Danish krone");
                return Create<CurrencyReadOnly>(state);
            }

            private static ShippingMethodReadOnly ShippingMethod()
            {
                var state = Create<ShippingMethodState>(Guid.NewGuid(), Guid.NewGuid(), "post", default(ShippingCalculationMode), true);
                Set(state, nameof(ShippingMethodState.Name), "Post");
                Set(state, nameof(ShippingMethodState.Sku), "SHIP");
                return Create<ShippingMethodReadOnly>(state);
            }
        }

        private class CapturingLogger : DispatchProxy
        {
            public List<(string Method, object?[] Args)> Entries { get; } = [];

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod!.Name != "IsEnabled")
                {
                    Entries.Add((targetMethod.Name, Flatten(args)));
                }

                return targetMethod.ReturnType == typeof(bool) ? true : null;
            }

            private static object?[] Flatten(object?[]? args)
                => (args ?? []).SelectMany(a => a is object?[] arr ? arr : [a]).ToArray();
        }
    }
}
