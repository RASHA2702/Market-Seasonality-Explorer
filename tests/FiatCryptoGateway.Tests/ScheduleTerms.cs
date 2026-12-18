using FiatCryptoGateway.Application.Merchants;
using FiatCryptoGateway.Domain.Pricing;
using FiatCryptoGateway.Domain.Settlement;

namespace FiatCryptoGateway.Tests;

/// <summary>
/// Merchant terms a test can change while the services run: each merchant named has the schedule it was given, every other merchant
/// the gateway's standard rules.
/// </summary>
internal sealed class ScheduleTerms(Dictionary<string, MerchantScheduleTerms> schedules) : IMerchantTerms
{
    public void Set(string clientId, MerchantScheduleTerms schedule) => schedules[clientId] = schedule;

    public MerchantTerms Find(string clientId) =>
        schedules.TryGetValue(clientId, out var schedule) ? new MerchantTerms(MerchantFeeTerms.None, schedule) : MerchantTerms.Standard;
}
