using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Flurl.Http;
using Umbraco.Commerce.PaymentProviders.Api.Models;
using Umbraco.Commerce.PaymentProviders.Nets.Easy.Api;

namespace Umbraco.Commerce.PaymentProviders.Api
{
    public class NetsEasyClient
    {
        private readonly NetsEasyClientConfig _config;

        public NetsEasyClient(NetsEasyClientConfig config)
        {
            _config = config;
        }

        public async Task<NetsPaymentResult> CreatePaymentAsync(NetsPaymentRequest data, CancellationToken cancellationToken = default)
        {
            return await RequestAsync("/v1/payments/", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .PostJsonAsync(data, cancellationToken: ct)
                .ReceiveJson<NetsPaymentResult>().ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<NetsPaymentDetails> GetPaymentAsync(string paymentId, CancellationToken cancellationToken = default)
        {
            return await RequestAsync($"/v1/payments/{paymentId}", async (req, ct) => await req
                .GetJsonAsync<NetsPaymentDetails>(cancellationToken: ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<string> CancelPaymentAsync(string paymentId, object data, CancellationToken cancellationToken = default)
        {
            // Nets answers a cancel with 204 No Content, so read the body as text rather than JSON
            return await RequestAsync($"/v1/payments/{paymentId}/cancels", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .PostJsonAsync(data, cancellationToken: ct)
                .ReceiveString().ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        internal async Task TerminatePaymentAsync(string paymentId, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(paymentId);

            // The id is sent as one path segment. A dot segment would be resolved away by the URI
            // layer and move the request out of /v1/payments/, so it is refused outright.
            if (paymentId is "." or "..")
            {
                throw new ArgumentException("Payment id is not a valid path segment.", nameof(paymentId));
            }

            // Nets answers a terminate with 204 No Content
            await RequestAsync($"/v1/payments/{Uri.EscapeDataString(paymentId)}/terminate", async (req, ct) => await req
                .PutAsync(cancellationToken: ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<NetsCharge> ChargePaymentAsync(string paymentId, object data, CancellationToken cancellationToken = default)
        {
            return await RequestAsync($"/v1/payments/{paymentId}/charges", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .PostJsonAsync(data, cancellationToken: ct)
                .ReceiveJson<NetsCharge>().ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<NetsRefund> RefundPaymentAsync(string chargeId, object data, CancellationToken cancellationToken = default)
        {
            return await RequestAsync($"/v1/charges/{chargeId}/refunds", async (req, ct) => await req
                .WithHeader("Content-Type", "application/json")
                .PostJsonAsync(data, cancellationToken: ct)
                .ReceiveJson<NetsRefund>().ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        private async Task<TResult> RequestAsync<TResult>(string url, Func<IFlurlRequest, CancellationToken, Task<TResult>> func, CancellationToken cancellationToken = default)
        {
            var result = default(TResult);

            try
            {
                var req = new FlurlRequest(_config.BaseUrl + url)
                        .WithSettings(x =>
                        {
                            var jsonSettings = new System.Text.Json.JsonSerializerOptions
                            {
                                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                                UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
                            };
                            x.JsonSerializer = new CustomFlurlJsonSerializer(jsonSettings);
                        })
                        .WithHeader("Authorization", _config.Authorization);

                result = await func.Invoke(req, cancellationToken).ConfigureAwait(false);
            }
            catch (FlurlHttpException ex)
            {
                throw;
            }

            return result;
        }
    }
}
