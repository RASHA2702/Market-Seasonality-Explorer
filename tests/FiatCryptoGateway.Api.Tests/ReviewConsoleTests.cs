using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.RegularExpressions;
using FiatCryptoGateway.Api.Contracts;
using FiatCryptoGateway.Application.Ports;
using FiatCryptoGateway.Application.Webhooks;
using FiatCryptoGateway.Domain.Payments;
using FiatCryptoGateway.Domain.Wallets;
using FiatCryptoGateway.Sandbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace FiatCryptoGateway.Api.Tests;

/// <summary>The compliance console page and the reviewer endpoints added for it.</summary>
public sealed partial class ReviewConsoleTests(GatewayApiFactory factory) : IClassFixture<GatewayApiFactory>
{
    [Fact]
    public async Task ConsolePage_IsLockedDownAndHoldsNoData()
    {
        using var browser = factory.CreateClient();

        using var response = await browser.GetAsync(new Uri("/review", UriKind.Relative));
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        var nonce = NonceInPolicy().Match(policy).Groups[1].Value;
        Assert.NotEmpty(nonce);
        Assert.Contains("default-src 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("form-action 'none'", policy, StringComparison.Ordinal); // no form can send a password anywhere by itself
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
        Assert.Contains($"<script nonce=\"{nonce}\">", page, StringComparison.Ordinal);
        Assert.Contains($"<style nonce=\"{nonce}\">", page, StringComparison.Ordinal);
        Assert.DoesNotContain("__NONCE__", page, StringComparison.Ordinal);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Contains("data-time-zone=\"Asia/Kolkata\"", page, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"username\"", page, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"current-password\"", page, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"one-time-code\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Reviewer key", page, StringComparison.Ordinal);
        Assert.Contains("[hidden] { display: none !important; }", page, StringComparison.Ordinal); // signed-out controls stay hidden
        foreach (var id in new[] { "count-open", "backup-state", "open-list", "backup-list", "email-list" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal); // the backups and alerts view
        }
        Assert.DoesNotMatch("(src|href)=\"(https?:)?//", page); // nothing loaded from other sites
    }

    [Fact]
    public async Task ConsolePage_ListsPaymentsInCrypto_AmongTheHeldAndFrozenOnes_AndDecidesThemThroughTheirOwnRoutes()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        // Both kinds are asked for, listed together, and told apart; each is decided through its own routes.
        Assert.Contains("api('/v1/review/queue'), api('/v1/review/frozen')", page, StringComparison.Ordinal);
        Assert.Contains("api('/v1/review/crypto-payments/queue'), api('/v1/review/crypto-payments/frozen')", page, StringComparison.Ordinal);
        Assert.Contains("renderHeld(held, cryptoHeld);", page, StringComparison.Ordinal);
        Assert.Contains("renderFrozen(frozen, cryptoFrozen);", page, StringComparison.Ordinal);
        Assert.Contains("base: '/v1/review/orders/' + item.orderId", page, StringComparison.Ordinal);
        Assert.Contains("base: '/v1/review/crypto-payments/' + item.paymentId", page, StringComparison.Ordinal);
        foreach (var decision in new[] { "decision('Approve', item.base + '/approve')", "decision('Reject', item.base + '/reject'", "decision('Freeze and report', item.base + '/freeze'", "decision('Release for refund', item.base + '/release')" })
        {
            Assert.Contains(decision, page, StringComparison.Ordinal);
        }

        Assert.Contains("text: 'In crypto'", page, StringComparison.Ordinal);
        Assert.Contains("'Paying wallet'", page, StringComparison.Ordinal);
        Assert.DoesNotContain("'/v1/review/orders/' + item.orderId + '/approve'", page, StringComparison.Ordinal);   // no decision is tied to orders alone any more
        Assert.Contains("'Order or payment'", page, StringComparison.Ordinal);                                        // a difference may be about either
    }

    [Fact]
    public async Task ConsolePage_SaysHowAHeldPaymentMayHaveBeenPaid_NamingEveryMethodACustomerCanPayBy()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        // A method added to the gateway has no words here, so this fails until the page and this list both name it.
        var words = new Dictionary<PaymentMethod, string>
        {
            [PaymentMethod.Card] = "card", [PaymentMethod.Upi] = "UPI",
            [PaymentMethod.Netbanking] = "netbanking", [PaymentMethod.BankTransfer] = "bank transfer",
        };
        var lead = Regex.Match(page, "<h2>Held payments</h2>\\s*<p class=\"lead\">(?<lead>[^<]*)</p>").Groups["lead"].Value;
        Assert.All(Enum.GetValues<PaymentMethod>(), method => Assert.Contains(words[method], lead, StringComparison.Ordinal));
        Assert.Contains("or in crypto", lead, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_OffersARefund_OnlyForAPaymentInRupeesHeldByTheRiskRulesAlone()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        Assert.Contains("const heldForRiskAlone = (item) => item.kind === 'order' && item.reasons.length > 0 && item.reasons.every((reason) => reason.startsWith('RISK_'));", page, StringComparison.Ordinal);
        Assert.Contains("heldForRiskAlone(item) ? decision('Refund the customer', item.base + '/refund', { danger: true }) : null", page, StringComparison.Ordinal);
        Assert.Contains("A payment in rupees held only by the risk rules (reasons starting RISK_) can instead be refunded to the customer at once.", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_ListsPayoutsWaitingForAPerson_AndOffersOnlyTheDecisionsThatCanBeTaken()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        foreach (var id in new[] { "payouts", "count-payouts", "hint-payouts", "payout-list" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("class=\"tile\" href=\"#payouts\"", page, StringComparison.Ordinal);
        Assert.Contains("Payouts waiting</span>", page, StringComparison.Ordinal);
        Assert.Contains("byId('count-payouts').textContent = payouts.length;", page, StringComparison.Ordinal);
        Assert.Contains("const base = '/v1/review/crypto-payments/' + item.paymentId;", page, StringComparison.Ordinal);
        Assert.Contains("item.canRetry ? decision('Send again', base + '/retry-payout') : null", page, StringComparison.Ordinal);          // only what the API allows
        Assert.Contains("item.canRedirect ? decision('Send to the account in use', base + '/redirect-payout') : null", page, StringComparison.Ordinal);
        Assert.Contains("DESTINATION_WITHDRAWN: 'Account withdrawn', RETRIES_STOPPED: 'Not sent again by itself'", page, StringComparison.Ordinal);
        Assert.Contains("PAYOUT_DESTINATION_REJECTED: 'The bank sent it back'", page, StringComparison.Ordinal);
        Assert.Contains("CRYPTO_SOLD: 'Sold, no payout on record'", page, StringComparison.Ordinal);                                    // not "not sent": the network may have taken one
        Assert.Contains("['Sent', item.attempts === 0 ? 'none on record'", page, StringComparison.Ordinal);
        Assert.Contains("h('code', { text: item.destination })", page, StringComparison.Ordinal);                                      // masked, as the API gives it
        Assert.Contains("h('code', { text: item.merchantsCurrentDestination })", page, StringComparison.Ordinal);
        Assert.Contains("'none: the merchant has to add one'", page, StringComparison.Ordinal);
        Assert.Contains("history({ kind: 'crypto', base })", page, StringComparison.Ordinal);                                           // the full record, with the sale and payouts
        Assert.Contains("...(item.kind === 'crypto' ? saleAndPayouts(record) : [])", page, StringComparison.Ordinal);              // nodes, spread: never "null" or an array as text
        Assert.Contains("if (!record.sale && !record.payouts?.length) { return []; }", page, StringComparison.Ordinal);
        Assert.Contains("h('h3', { text: 'Sale of the crypto' })", page, StringComparison.Ordinal);
        Assert.Contains("p.completedAt ? when(p.completedAt) : 'not confirmed'", page, StringComparison.Ordinal);
        Assert.Contains("'No payouts are waiting for you.'", page, StringComparison.Ordinal);
        Assert.Contains("'destination-list', 'payout-list',", page, StringComparison.Ordinal);                                          // forgotten at sign-out like the rest
    }

    [Fact]
    public async Task ConsolePage_ListsPayoutAccountsToReview_WithTheTwoNamesToCompare_AndDecidesThemThroughTheirOwnRoutes()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        foreach (var id in new[] { "destinations", "count-destinations", "destination-list" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("api('/v1/review/payout-destinations')", page, StringComparison.Ordinal);
        Assert.Contains("renderDestinations(destinations);", page, StringComparison.Ordinal);
        Assert.Contains("['Name on the account', destination.holderName]", page, StringComparison.Ordinal);     // the bank's name, beside the merchant's own
        Assert.Contains("destination.merchantName", page, StringComparison.Ordinal);
        Assert.Contains("decision('Approve', '/v1/review/payout-destinations/' + destination.destinationId + '/approve')", page, StringComparison.Ordinal);
        Assert.Contains("decision('Reject', '/v1/review/payout-destinations/' + destination.destinationId + '/reject', { danger: true })", page, StringComparison.Ordinal);
        Assert.Contains("destination.screening === 'Blocked' ? null : decision('Approve'", page, StringComparison.Ordinal);   // a sanctioned holder can only be rejected
        Assert.Contains("'wallet-list', 'destination-list',", page, StringComparison.Ordinal);                               // forgotten at sign-out like the rest
        Assert.Contains("byId('count-destinations').textContent = destinations.length;", page, StringComparison.Ordinal);
        Assert.Contains("'No payout accounts are waiting for review.'", page, StringComparison.Ordinal);
        Assert.Contains("text: 'Name: ' + destination.nameMatch.toLowerCase()", page, StringComparison.Ordinal);
        Assert.Contains("(destination.nameMatch === 'Matched' ? '' : ' warn')", page, StringComparison.Ordinal);                // anything but a match is flagged
        Assert.Contains("text: 'Screening: ' + destination.screening", page, StringComparison.Ordinal);
        Assert.Contains("(destination.screening === 'Low' ? '' : ' warn')", page, StringComparison.Ordinal);
        Assert.Contains("destination.kind === 'UpiAddress' ? 'UPI address' : 'Bank account'", page, StringComparison.Ordinal);
        Assert.Contains("h('code', { text: destination.display })", page, StringComparison.Ordinal);                             // the masked form, in code type like an address
        Assert.Contains("wallets, destinations, payouts, runs", page, StringComparison.Ordinal);                                  // asked for, and taken, in the same order
        Assert.Contains("api('/v1/review/settlement-wallets'),\n      api('/v1/review/payout-destinations'), api('/v1/review/crypto-payments/payouts'),\n      api('/v1/review/reconciliation/runs?limit=60')", page.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("renderWallets(wallets);\n    renderDestinations(destinations);\n    renderPayouts(payouts);\n    renderReconciliation(runs);", page.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("class=\"tile\" href=\"#destinations\"", page, StringComparison.Ordinal);
        Assert.Contains("Payout accounts to review</span>", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_ListsCardDisputes_NearestDeadlineFirst_AndMarksTheOnesWaitingForTheMerchantWithTheHoursTheAlertSettingsGive()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));
        var flat = page.Replace("\r\n", "\n", StringComparison.Ordinal);

        foreach (var id in new[] { "disputes", "count-disputes", "hint-disputes", "dispute-list", "ended-summary", "ended-dispute-list" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("class=\"tile\" href=\"#disputes\"", page, StringComparison.Ordinal);
        Assert.Contains("Card disputes going</span>", page, StringComparison.Ordinal);
        // Asked for with the rest and shown after them, in the order the answers come back.
        Assert.Contains("api('/v1/review/system'),\n      api('/v1/review/disputes'), api('/v1/review/disputes/ended'), api('/v1/review/refunds/pending'),\n      api('/v1/review/merchants/owing'),\n      api('/v1/review/bank-credits'), api('/v1/review/bank-credits/returned'),\n", flat, StringComparison.Ordinal);
        Assert.Contains("ledger, system, disputes, endedDisputes, pendingRefunds, owing,\n      bankCredits, returnedCredits, ", flat, StringComparison.Ordinal);
        Assert.Contains("renderSystem(system);\n    renderDisputes(disputes, endedDisputes, system.alerts);\n    renderPendingRefunds(pendingRefunds, system.alerts);", flat, StringComparison.Ordinal);
        // The list keeps the order the server gave (nearest deadline first); the page never sorts it.
        Assert.Contains("fill('dispute-list', ongoing, (dispute) => h('article',", page, StringComparison.Ordinal);
        Assert.DoesNotContain(".sort(", page[page.IndexOf("function renderDisputes", StringComparison.Ordinal)..page.IndexOf("function renderPendingRefunds", StringComparison.Ordinal)], StringComparison.Ordinal);
        // Marked while waiting for the merchant, with the hours the alert settings give or less to go; never once with the network.
        // The number is the server's, not the page's, and the lead says what it is.
        Assert.Contains("function renderDisputes(ongoing, ended, alerts) {\n    const soonHours = alerts.disputeDeadlineWarnHours;", page.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("byId('dispute-mark-note').textContent = ', and a dispute is marked when the merchant has ' + soonHours + (soonHours === 1 ? ' hour' : ' hours') + ' or less';", page, StringComparison.Ordinal);
        Assert.Contains("The nearest deadline comes first<span id=\"dispute-mark-note\"></span>.</p>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("disputeSoonHours", page, StringComparison.Ordinal);
        Assert.Contains("const waiting = (dispute) => dispute.status === 'Open';", page, StringComparison.Ordinal);
        Assert.Contains("const soon = (dispute) => waiting(dispute) && dispute.hoursToRespond <= soonHours;", page, StringComparison.Ordinal);
        Assert.Contains("class: 'item' + (soon(dispute) ? ' overdue' : '')", page, StringComparison.Ordinal);
        Assert.Contains("waiting(dispute) ? h('span', { class: 'badge' + (soon(dispute) ? ' warn' : ''), text: timeLeft(dispute.hoursToRespond) }) : null", page, StringComparison.Ordinal);
        Assert.Contains("setTile('count-disputes', 'hint-disputes', String(ongoing.length), '', due ? due + ' due soon' : '', due > 0);", page, StringComparison.Ordinal);
        // What is left, as the server counted it: negative once the deadline has passed.
        Assert.Contains("if (hours < 0) { return 'Deadline passed'; }", page, StringComparison.Ordinal);
        Assert.Contains("if (hours < 1) { return 'Under an hour left'; }", page, StringComparison.Ordinal);
        Assert.Contains("if (whole < 48) { return whole + (whole === 1 ? ' hour left' : ' hours left'); }", page, StringComparison.Ordinal);
        Assert.Contains("return Math.floor(whole / 24) + ' days' + (rest ? ' ' + rest + ' h' : '') + ' left';", page, StringComparison.Ordinal);
        // Whose it is, with the name the merchant goes by when it has one.
        Assert.Contains("item.merchant + (item.merchantName === item.merchant ? '' : ' (' + item.merchantName + ')')", page, StringComparison.Ordinal);
        Assert.Contains("'No card disputes are going.'", page, StringComparison.Ordinal);
        // The ones that ended: the outcome is the last step by number, whatever order the steps arrive in.
        Assert.Contains("dispute.events.reduce((latest, entry) => (entry.sequence > latest.sequence ? entry : latest))", page, StringComparison.Ordinal);
        Assert.Contains("'Recently ended (' + ended.length + ')'", page, StringComparison.Ordinal);
        Assert.Contains("'No disputes have ended yet.'", page, StringComparison.Ordinal);
        // What was sent to the merchant is read when opened; a merchant with no address is not shown as failed.
        Assert.Contains("api('/v1/review/disputes/' + dispute.disputeId + '/webhooks')", page, StringComparison.Ordinal);
        Assert.Contains("const noAddress = (delivery) => delivery.lastError === 'NO_WEBHOOK_CONFIGURED';", page, StringComparison.Ordinal);
        Assert.Contains("noAddress(delivery) ? ['', 'Not sent']", page, StringComparison.Ordinal);
        // Forgotten at sign-out like the rest.
        Assert.Contains("'frozen-list', 'dispute-list', 'ended-dispute-list', 'refund-list', 'bank-credit-list', 'bank-returned-list', 'owing-list', 'reconciliation-list',", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_ShowsEachDisputeWithItsCaseAndDeadline_TheMerchantsAnswer_ItsHistory_AndWhatTheMerchantWasToldAboutIt()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));
        var code = DisputeCode(page);

        // The headline of each: how much, why, where it stands and (while it waits for the merchant) how long is left.
        Assert.Equal(2, Occurrences(code, "money(dispute.amount, dispute.currency)")); // in the list and in the ended ones
        Assert.Contains("h('span', { class: 'amount', text: money(dispute.amount, dispute.currency) }),", code, StringComparison.Ordinal);
        Assert.Contains("h('span', { class: 'muted', text: disputeReasons[dispute.reason] ?? dispute.reason }),", code, StringComparison.Ordinal);
        Assert.Contains("h('span', { class: 'badge', text: disputeStatuses[dispute.status] ?? dispute.status }),", code, StringComparison.Ordinal);
        // Each fact under the field it comes from.
        foreach (var row in new[]
        {
            "['Merchant', whoseDispute(dispute)],",
            "['Network case', h('code', { text: dispute.networkCaseId })],",
            "['Opened', when(dispute.openedAt)],",
            "['The merchant must answer by', when(dispute.respondBy)],",
            "['Order', h('code', { text: dispute.orderId })],",
            "['Dispute', h('code', { text: dispute.disputeId })],",
        })
        {
            Assert.Contains(row, code, StringComparison.Ordinal);
        }

        // The merchant's answer when there is one, and a plain "not answered" when there is not.
        Assert.Contains("dispute.evidence ? merchantsAnswer(dispute) : h('p', { class: 'muted', text: 'The merchant has not answered.' }),", code, StringComparison.Ordinal);
        Assert.Contains("'The merchant’s answer, sent ' + when(dispute.evidence.submittedAt),", code, StringComparison.Ordinal);
        // The history, each step with its cause in words.
        Assert.Contains("entry.sequence, entry.from ?? '', entry.to, disputeCauses[entry.cause] ?? entry.cause, when(entry.occurredAt)", code, StringComparison.Ordinal);
        Assert.Contains("disputeHistory(dispute),\n      disputeNotifications(dispute)),", code.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        // The notifications, read once when opened (and again if reading them failed), each told apart: waiting, delivered, given up,
        // or not sent because the merchant has no address.
        Assert.Contains("if (!details.open || details.dataset.loaded) { return; }", code, StringComparison.Ordinal);
        Assert.Contains("delete details.dataset.loaded;", code, StringComparison.Ordinal);
        Assert.Contains("const states = { Delivered: ['ok', 'Delivered'], GaveUp: ['warn', 'Gave up'], Pending: ['', 'Waiting'] };", code, StringComparison.Ordinal);
        Assert.Contains("const [tone, label] = noAddress(delivery) ? ['', 'Not sent'] : (states[delivery.status] ?? ['', delivery.status]);", code, StringComparison.Ordinal);
        Assert.Contains("table(['#', 'State', 'Tries', 'Delivered', 'Gave up', 'Last error'], deliveries.map(", code, StringComparison.Ordinal);
        Assert.Contains("delivery.orderEventSequence, h('span', { class: 'badge ' + tone, text: label }), delivery.attempts,", code, StringComparison.Ordinal);
        Assert.Contains("delivery.deliveredAt ? when(delivery.deliveredAt) : '–', delivery.gaveUpAt && !noAddress(delivery) ? when(delivery.gaveUpAt) : '–',", code, StringComparison.Ordinal);
        Assert.Contains("noAddress(delivery) ? 'The merchant has no notification address' : (delivery.lastError ?? '')", code, StringComparison.Ordinal);
        Assert.Contains("'No notifications are recorded for this dispute.'", code, StringComparison.Ordinal);
        // The ones that ended: who, how much, why, how they ended and when, with a win told apart from a loss.
        Assert.Contains("table(['Merchant', 'Amount', 'Reason', 'Outcome', 'Ended', 'Network case'], ended.map((dispute) => {", code, StringComparison.Ordinal);
        Assert.Contains("whoseDispute(dispute), money(dispute.amount, dispute.currency), disputeReasons[dispute.reason] ?? dispute.reason,", code, StringComparison.Ordinal);
        Assert.Contains("h('span', { class: 'badge ' + (dispute.status === 'Won' ? 'ok' : 'warn'), text: disputeStatuses[dispute.status] ?? dispute.status }), ' ' + (disputeCauses[last.cause] ?? last.cause)", code, StringComparison.Ordinal);
        Assert.Contains("when(dispute.updatedAt), h('code', { text: dispute.networkCaseId }),", code, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_ShowsAMerchantsAnswerAsText_AndOnlyLetsAReviewerWatchADispute()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));
        var disputeCode = DisputeCode(page);
        var sections = page[page.IndexOf("<section class=\"card\" id=\"disputes\">", StringComparison.Ordinal)..page.IndexOf("<section class=\"card\" id=\"reconciliation\">", StringComparison.Ordinal)];

        // The merchant's own words go in as text: no markup in an answer, or in a name, becomes part of the page.
        Assert.Contains("h('p', { class: 'answer', text: dispute.evidence.text })", page, StringComparison.Ordinal);
        Assert.Contains(".answer { margin: 8px 0 0; padding: 10px 12px; border-radius: 10px; background: var(--chip); white-space: pre-wrap; }", page, StringComparison.Ordinal);

        // A long word in it is broken at the edge, as everywhere on the page: the rule is on the body, and an answer keeps it.
        var body = page[page.IndexOf("body { margin: 0;", StringComparison.Ordinal)..];
        Assert.Contains("overflow-wrap: anywhere;", body[..body.IndexOf('}', StringComparison.Ordinal)], StringComparison.Ordinal);
        foreach (var unsafeCall in new[] { "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "eval(" })
        {
            Assert.DoesNotContain(unsafeCall, page, StringComparison.Ordinal);
        }

        // Nothing there can be decided: the merchant answers (or accepts) and the card network rules.
        foreach (var control in new[] { "decision(", "'POST'", "'PUT'", "'DELETE'", "<button", "button" })
        {
            Assert.DoesNotContain(control, disputeCode, StringComparison.Ordinal);
        }

        foreach (var control in new[] { "<button", "<form", "<input", "<textarea", "<select" })
        {
            Assert.DoesNotContain(control, sections, StringComparison.Ordinal);
        }

        foreach (var route in new[] { "/evidence", "/accept", "/decide" })
        {
            Assert.DoesNotContain(route, page, StringComparison.Ordinal);
        }

        Assert.Contains("You only watch: nothing here can be decided.", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_NamesEveryReasonStatusAndCauseOfADispute_TheGatewayCanReport_AndNoOtherOnes()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        var causes = typeof(CardDisputeCauses).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!).Order().ToList();
        Assert.NotEmpty(causes);
        Assert.Equal(causes, Keys(Table(page, "disputeCauses")));
        Assert.Equal(Enum.GetNames<CardDisputeStatus>().Order(), Keys(Table(page, "disputeStatuses")));
        Assert.Equal(Enum.GetNames<CardDisputeReason>().Order(), Keys(Table(page, "disputeReasons")));

        // And each in the words a reviewer reads: a win must never read as a loss, nor a ruling for the merchant as one against.
        AssertWorded(
            Table(page, "disputeStatuses"),
            (nameof(CardDisputeStatus.Open), "Waiting for the merchant"),
            (nameof(CardDisputeStatus.UnderReview), "With the card network"),
            (nameof(CardDisputeStatus.Won), "Won"),
            (nameof(CardDisputeStatus.Lost), "Lost"));
        AssertWorded(
            Table(page, "disputeReasons"),
            (nameof(CardDisputeReason.Fraud), "The cardholder says they did not pay"),
            (nameof(CardDisputeReason.NotReceived), "The customer says it never came"),
            (nameof(CardDisputeReason.NotAsDescribed), "The customer says it was not as described"),
            (nameof(CardDisputeReason.Duplicate), "The customer says they were charged twice"),
            (nameof(CardDisputeReason.CreditNotProcessed), "The customer says a refund never came"),
            (nameof(CardDisputeReason.Other), "Another reason"));
        AssertWorded(
            Table(page, "disputeCauses"),
            (CardDisputeCauses.Opened, "The card network opened it"),
            (CardDisputeCauses.EvidenceSubmitted, "The merchant answered"),
            (CardDisputeCauses.Accepted, "The merchant accepted it"),
            (CardDisputeCauses.DeadlinePassed, "The merchant did not answer in time"),
            (CardDisputeCauses.RuledForMerchant, "The network ruled for the merchant"),
            (CardDisputeCauses.RuledAgainstMerchant, "The network ruled against the merchant"));
    }

    [Fact]
    public async Task ConsolePage_ListsTheRefundsTheCardNetworkHasNotConfirmed_MarkingTheOnesThatHaveWaitedTheMinutesTheAlertSettingsGive()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        foreach (var id in new[] { "refunds", "count-refunds", "hint-refunds", "refund-list" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("class=\"tile\" href=\"#refunds\"", page, StringComparison.Ordinal);
        Assert.Contains("Refunds not confirmed</span>", page, StringComparison.Ordinal);
        // Marked once it has waited the minutes the alert settings give; the number is the server's, and the lead says what it is.
        Assert.Contains("function renderPendingRefunds(refunds, alerts) {\n    const slowMinutes = alerts.refundPendingAfterMinutes;", page.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("byId('refund-mark-note').textContent = '. A refund that has waited ' + waited(slowMinutes) + ' or more is marked';", page, StringComparison.Ordinal);
        Assert.DoesNotContain("refundSlowMinutes", page, StringComparison.Ordinal);
        Assert.Contains("const isSlow = (refund) => refund.waitingMinutes >= slowMinutes;", page, StringComparison.Ordinal);
        Assert.Contains("const slow = refunds.filter(isSlow).length;", page, StringComparison.Ordinal);
        Assert.Contains("setTile('count-refunds', 'hint-refunds', String(refunds.length), '', slow ? slow + ' waiting too long' : '', slow > 0);", page, StringComparison.Ordinal);
        Assert.Contains("(minutes < 2 ? 'Under 2 minutes' : minutes < 120 ? minutes + ' minutes' : Math.floor(minutes / 60) + ' hours')", page, StringComparison.Ordinal);
        Assert.Contains("table(['Merchant', 'Amount', 'Asked', 'Waiting', 'Order', 'Refund']", page, StringComparison.Ordinal);
        // The six cells of a row, in the order of the six headings.
        Assert.Contains(
            "whoseDispute(refund), money(refund.amount, refund.currency), when(refund.requestedAt),\n"
            + "        h('span', { class: 'badge' + (isSlow(refund) ? ' warn' : ''), text: waited(refund.waitingMinutes) }),\n"
            + "        h('code', { text: short(refund.orderId) }), h('code', { text: short(refund.refundId) })]))",
            page.Replace("\r\n", "\n", StringComparison.Ordinal),
            StringComparison.Ordinal);
        Assert.Contains("byId('refund-list').replaceChildren(refunds.length\n      ? table(", page.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("'No refunds are waiting for the payment network.'", page, StringComparison.Ordinal);
        Assert.Contains("The gateway sends them again by itself, so nothing here needs a decision<span id=\"refund-mark-note\"></span>.</p>", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_ListsTheBankTransferMoneyNotFinishedWith_AndWhatWasSentBack_AndOnlyLetsAReviewerWatch()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));
        var flat = page.Replace("\r\n", "\n", StringComparison.Ordinal);

        foreach (var id in new[] { "bank-credits", "count-bank-credits", "hint-bank-credits", "bank-credit-list", "bank-returned-summary", "bank-returned-list" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("class=\"tile\" href=\"#bank-credits\"", page, StringComparison.Ordinal);
        Assert.Contains("Bank money waiting</span>", page, StringComparison.Ordinal);
        Assert.Contains("The gateway handles all of it by itself, so nothing here needs a decision.", page, StringComparison.Ordinal);
        Assert.Contains("renderOwing(owing, system.alerts, system.checkedAt);\n    renderBankCredits(bankCredits, returnedCredits);", flat, StringComparison.Ordinal);
        var code = flat[flat.IndexOf("function renderBankCredits", StringComparison.Ordinal)..flat.IndexOf("function renderOwing", StringComparison.Ordinal)];
        // The order the server gave; the page neither sorts nor decides what has waited too long, and offers no decision.
        Assert.DoesNotContain(".sort(", code, StringComparison.Ordinal);
        Assert.DoesNotContain("Minutes >", code, StringComparison.Ordinal);
        Assert.DoesNotContain("decision(", code, StringComparison.Ordinal);
        Assert.Contains("const late = waiting.filter((credit) => credit.overdue).length;", code, StringComparison.Ordinal);
        Assert.Contains("setTile('count-bank-credits', 'hint-bank-credits', String(waiting.length), '', late ? late + ' waiting too long' : '', late > 0);", code, StringComparison.Ordinal);
        Assert.Contains("class: 'item' + (credit.overdue ? ' overdue' : '')", code, StringComparison.Ordinal);
        Assert.Contains("h('span', { class: 'badge' + (credit.overdue ? ' warn' : ''), text: waited(credit.waitingMinutes) }),", code, StringComparison.Ordinal);
        // Each fact under its own name, from its own field, and every text as text.
        foreach (var row in new[]
        {
            "['Merchant', whoseMoney(credit)],",
            "['Order', credit.orderId ? h('code', { text: credit.orderId }) : null],",
            "['Arrived', when(credit.receivedAt) + ' by ' + credit.network.toUpperCase()],",
            "['From', credit.senderLabel],",
            "['Sent to account', h('code', { text: credit.accountNumber })],",
            "['Bank reference', h('code', { text: credit.bankReference })],",
        })
        {
            Assert.Contains(row, code, StringComparison.Ordinal);
        }

        Assert.Contains("table(['Merchant', 'Amount', 'Why', 'Arrived', 'Sent back', 'Bank reference', 'Return reference'], returned.map((credit) => [", code, StringComparison.Ordinal);
        Assert.Contains(
            "whoseMoney(credit), money(credit.amount, credit.currency), returnReasons[credit.returnReason] ?? credit.returnReason,\n"
            + "        when(credit.receivedAt), when(credit.returnedAt), h('code', { text: credit.bankReference }), h('code', { text: credit.returnReference })]))",
            code,
            StringComparison.Ordinal);
        Assert.Contains("const whoseMoney = (credit) => (credit.merchant ? whoseDispute(credit) : 'None: the account is not one of ours');", flat, StringComparison.Ordinal);
        Assert.Contains("'No bank transfer money is waiting.'", code, StringComparison.Ordinal);
        Assert.Contains("'No money has been sent back.'", code, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_NamesEveryStepAndReasonOfBankTransferMoney_TheGatewayCanReport_AndNoOtherOnes()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        // Money applied to its payment is finished with and is never listed, so it needs no words.
        AssertWorded(
            Table(page, "bankStatuses"),
            (nameof(BankCreditStatus.Received), "Not yet matched"),
            (nameof(BankCreditStatus.Matched), "Paying an order"),
            (nameof(BankCreditStatus.ToReturn), "To be sent back"),
            (nameof(BankCreditStatus.Returned), "Sent back"));
        Assert.Equal(Enum.GetNames<BankCreditStatus>().Where(name => name != nameof(BankCreditStatus.Applied)).Order(), Keys(Table(page, "bankStatuses")));
        Assert.Equal(BankCreditReturnReasons.All.Order(), Keys(Table(page, "returnReasons")));
        AssertWorded(
            Table(page, "returnReasons"),
            (BankCreditReturnReasons.UnknownReference, "Sent to an account that is not one of ours"),
            (BankCreditReturnReasons.WrongAmount, "Not the amount asked for"),
            (BankCreditReturnReasons.LateOrClosed, "Arrived after the time to pay"),
            (BankCreditReturnReasons.AlreadyPaid, "The order was already paid"),
            (BankCreditReturnReasons.OrderClosed, "The order had closed"));
    }

    [Fact]
    public async Task ConsolePage_NamesWhateverCanBeSo_OfPeopleWithWallets_AndNothingElse()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        var standings = Table(page, "papersStandings");
        Assert.Equal(Enum.GetNames<PersonCheckStatus>().Order(), Keys(standings));
        Assert.Contains($"{nameof(PersonCheckStatus.UnderReview)}: ['Waiting for a decision', 'wait'], {nameof(PersonCheckStatus.Approved)}: ['Approved', 'ok']", standings, StringComparison.Ordinal);
        Assert.Contains($"{nameof(PersonCheckStatus.Rejected)}: ['Rejected', 'warn']", standings, StringComparison.Ordinal);
        Assert.Contains($"{nameof(PersonCheckStatus.Revoked)}: ['Approval taken back', 'warn'], {nameof(PersonCheckStatus.Replaced)}: ['Replaced by newer ones', '']", standings, StringComparison.Ordinal);
        AssertWorded(
            Table(page, "papersFindings"),
            (nameof(PersonFinding.HoldsPublicOffice), "the person holds a public office"),
            (nameof(PersonFinding.PassportReportedLost), "the passport was reported lost or stolen"),
            (nameof(PersonFinding.OnSanctionsList), "the person is on a sanctions list"));
        Assert.Equal(Enum.GetNames<PersonFinding>().Order(), Keys(Table(page, "papersFindings")));
        AssertWorded(
            Table(page, "toldAboutPapers"),
            ("NoPapers", "To send a passport and a visa"),
            ("UnderReview", "That the papers are being checked"),
            ("NotAccepted", "That the papers were not accepted, and not why"),
            ("Approved", "That the papers are approved"),
            ("VisaOver", "That the visa has ended"));
        AssertWorded(
            Table(page, "personActionNames"),
            (nameof(WalletHolderActionKind.SignedUp), "Signed up"),
            (nameof(WalletHolderActionKind.PapersSent), "Papers sent"),
            (nameof(WalletHolderActionKind.PapersNotAccepted), "Papers refused at once"),
            (nameof(WalletHolderActionKind.PapersApproved), "Papers approved"),
            (nameof(WalletHolderActionKind.PapersRejected), "Papers rejected"),
            (nameof(WalletHolderActionKind.ApprovalRevoked), "Approval taken back"),
            (nameof(WalletHolderActionKind.Frozen), "Wallet frozen"),
            (nameof(WalletHolderActionKind.FreezeLifted), "Freeze lifted"),
            (nameof(WalletHolderActionKind.PinChosen), "PIN chosen"),
            (nameof(WalletHolderActionKind.PinBlocked), "PIN blocked after wrong ones"),
            (nameof(WalletHolderActionKind.PhoneRemembered), "Phone remembered"),
            (nameof(WalletHolderActionKind.PhoneForgotten), "Phone forgotten"));
        Assert.Equal(Enum.GetNames<WalletHolderActionKind>().Order(), Keys(Table(page, "personActionNames")));
    }

    [Fact]
    public async Task ConsolePage_ListsTheMerchantsThatOwe_AsTheServerOrdersThem_MarkingTheOnesWithNothingWaitingThatHaveOwedTheDaysTheAlertSettingsGive()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));
        var flat = page.Replace("\r\n", "\n", StringComparison.Ordinal);

        foreach (var id in new[] { "owing", "count-owing", "hint-owing", "owing-list", "owing-mark-note" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("class=\"tile\" href=\"#owing\"", page, StringComparison.Ordinal);
        Assert.Contains("Merchants that owe</span>", page, StringComparison.Ordinal);
        Assert.Contains("<h2>Merchants that owe the gateway</h2>", page, StringComparison.Ordinal);
        // Read with the rest and shown after the refunds, with the settings and the server's clock that the alert goes by.
        Assert.Contains("api('/v1/review/merchants/owing')", page, StringComparison.Ordinal);
        Assert.Contains("renderPendingRefunds(pendingRefunds, system.alerts);\n    renderOwing(owing, system.alerts, system.checkedAt);", flat, StringComparison.Ordinal);
        // The list keeps the order the server gave (the longest debt first); the page never sorts it.
        var shown = page[page.IndexOf("function renderOwing", StringComparison.Ordinal)..page.IndexOf("const aboutNames", StringComparison.Ordinal)];
        Assert.DoesNotContain(".sort(", shown, StringComparison.Ordinal);
        Assert.Contains("fill('owing-list', merchants, (merchant) => h('article',", shown, StringComparison.Ordinal);
        // Marked as the alert reports it: nothing waiting, and owed the settings' days or more, counted on the server's clock. The number
        // is the server's, not the page's, and the lead says what it is.
        Assert.Contains("function renderOwing(merchants, alerts, checkedAt) {\n    const markDays = alerts.merchantOwesAfterDays;", flat, StringComparison.Ordinal);
        Assert.Contains("byId('owing-mark-note').textContent = markDays + (markDays === 1 ? ' day' : ' days') + ' or more';", shown, StringComparison.Ordinal);
        Assert.Contains("const now = new Date(checkedAt);", shown, StringComparison.Ordinal);
        Assert.Contains("const owedFor = (merchant) => now - new Date(merchant.owingSince);", shown, StringComparison.Ordinal);
        Assert.Contains("const overdue = (merchant) => merchant.nothingWaiting && owedFor(merchant) >= markDays * 86400000;", shown, StringComparison.Ordinal);
        Assert.Contains("const tooLong = merchants.filter(overdue).length;", shown, StringComparison.Ordinal);
        Assert.Contains("setTile('count-owing', 'hint-owing', String(merchants.length), '', tooLong ? tooLong + ' owed too long' : '', tooLong > 0);", shown, StringComparison.Ordinal);
        Assert.Contains("class: 'item' + (overdue(merchant) ? ' overdue' : '')", shown, StringComparison.Ordinal);
        Assert.Contains("h('span', { class: 'badge' + (overdue(merchant) ? ' warn' : ''), text: 'Nothing waiting to take it from' })", shown, StringComparison.Ordinal);
        Assert.Contains("h('span', { class: 'badge ok', text: 'A payment is waiting' })", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("owedTooLongDays", page, StringComparison.Ordinal);
        // What it owes in each currency, and since when, and when its next payment falls due.
        Assert.Contains("merchant.debts.map((debt) => h('span', { class: 'amount', text: money(debt.owes.amount, debt.owes.asset) }))", shown, StringComparison.Ordinal);
        Assert.Contains("['Owed since', merchant.debts.map((debt) => h('div', { text: money(debt.owes.amount, debt.owes.asset) + ', since ' + when(debt.since) }))]", shown, StringComparison.Ordinal);
        Assert.Contains("['Next payment falls due', merchant.nextSettlementAt ? when(merchant.nextSettlementAt) : 'None is waiting']", shown, StringComparison.Ordinal);
        Assert.Contains("['Owed for', days(merchant) < 1 ? 'Under a day' : days(merchant) + (days(merchant) === 1 ? ' day' : ' days')]", shown, StringComparison.Ordinal);
        // Whole days, rounded down: a debt of a day and a half has been owed for one day, never two.
        Assert.Contains("const days = (merchant) => Math.floor(owedFor(merchant) / 86400000);", shown, StringComparison.Ordinal);
        Assert.Contains("merchant.merchant === merchant.clientId ? merchant.clientId : merchant.merchant + ' (' + merchant.clientId + ')'", shown, StringComparison.Ordinal);
        Assert.Contains("'No merchant owes the gateway anything.'", shown, StringComparison.Ordinal);
        // Nothing here records a repayment or writes a debt off, and the lead says why.
        Assert.DoesNotContain("api('/v1/review/merchants/owing', 'POST'", page, StringComparison.Ordinal);
        Assert.Contains("You cannot record a repayment or write a debt off yet, so a debt stays until a settlement takes it.</p>", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_ShowsWhetherTheMerchantsBooksAddUpToTheLedger_AndHowManyEntriesBelongToNoMerchant()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        foreach (var id in new[] { "ledger-state", "merchants-books-state", "hint-merchants-books" })
        {
            Assert.Contains($"id=\"{id}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("Merchants’ books</span>", page, StringComparison.Ordinal);
        Assert.Contains("books.textContent = balances.merchantsAddUp ? 'Add up' : 'Do not add up';", page, StringComparison.Ordinal);
        Assert.Contains("books.className = 'count ' + (balances.merchantsAddUp ? 'good' : 'bad');", page, StringComparison.Ordinal);
        Assert.Contains("const unattributed = balances.unattributedEntries.length;", page, StringComparison.Ordinal);
        Assert.Contains("byId('hint-merchants-books').textContent = unattributed ? unattributed + (unattributed === 1 ? ' entry belongs' : ' entries belong') + ' to no merchant' : '';", page, StringComparison.Ordinal);
        // People's wallets are checked against the ledger the same way, and the tile says how much they hold.
        Assert.Contains("id=\"wallets-books-state\">–</span><span class=\"label\">People’s wallets</span><span class=\"hint\" id=\"hint-wallets-books\"></span>", page, StringComparison.Ordinal);
        Assert.Contains("held.textContent = wallets.addUp ? 'Add up' : 'Do not add up';", page, StringComparison.Ordinal);
        Assert.Contains("held.className = 'count ' + (wallets.addUp ? 'good' : 'bad');", page, StringComparison.Ordinal);
        Assert.Contains("? wallets.differences.length + (wallets.differences.length === 1 ? ' does' : ' do') + ' not match the ledger'", page, StringComparison.Ordinal);
        Assert.Contains(": wallets.count ? wallets.count + (wallets.count === 1 ? ' wallet holds ' : ' wallets hold ') + amounts : 'None yet';", page, StringComparison.Ordinal);
        Assert.Contains("hint.className = wallets.addUp ? 'hint calm' : 'hint';", page, StringComparison.Ordinal);
        // The ledger's own balance is still shown as it was, next to it.
        Assert.Contains("state.textContent = balances.balancedPerAsset ? 'Balanced' : 'Out of balance';", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsolePage_NamesTheNewestDayCheckedInReconciliation_NotTheRunMadeLast()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));
        var flat = page.Replace("\r\n", "\n", StringComparison.Ordinal);

        // Runs arrive newest first, so the first clean one would be the one made last, and an older day checked again after a newer one
        // would be named instead of the newest. The day is what is compared.
        Assert.Contains("const newestClean = [...latest.values()].filter((run) => run.clean)\n      .reduce((newest, run) => (newest === null || run.day > newest.day ? run : newest), null);", flat, StringComparison.Ordinal);
        Assert.Contains("\n      newestClean ? 'No differences. The newest day checked is ' + newestClean.day + ' (' + newestClean.provider + ').' : 'No reconciliation runs yet.');", flat, StringComparison.Ordinal);
        Assert.DoesNotContain("find((run) => run.clean)", page, StringComparison.Ordinal);
        Assert.DoesNotContain("The latest clean run checked", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedNotifications_SayWhatEachOneIsAbout_WhateverItIsAbout()
    {
        using var browser = factory.CreateClient();

        var page = await browser.GetStringAsync(new Uri("/review", UriKind.Relative));

        Assert.Contains("payment_order: 'Order', crypto_payment: 'Payment', settlement_wallet: 'Wallet', payout_destination: 'Payout account'", page, StringComparison.Ordinal);
        Assert.Contains("(aboutNames[delivery.about] ?? 'Item')", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGivenUpNotificationAboutAPayoutAccount_IsListedForReviewers_AndCanBeSentAgain()
    {
        var sender = new SwitchableSender();
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Webhooks:MaxAttempts", "1");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://merchant.example/hooks");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookSecret", "test-only-merchant-webhook-secret-0123456789");
            builder.ConfigureTestServices(services => services.AddSingleton<IWebhookSender>(sender));
        });
        var (merchantA, _, reviewer) = await ClientsAsync(host);
        using var registered = await merchantA.PostAsJsonAsync(
            new Uri("/v1/payout-destinations", UriKind.Relative), new { kind = "UpiAddress", upiAddress = SandboxBeneficiaries.UpiMatching });
        var destination = (await registered.Content.ReadFromJsonAsync<PayoutDestinationResponse>())!;
        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var failed = await reviewer.GetFromJsonAsync<List<FailedDeliveryResponse>>("/v1/review/webhooks/failed");

        var failure = Assert.Single(failed!, delivery => delivery.About == "payout_destination");
        Assert.Equal((destination.DestinationId, "client-a", "payout_destination.status_changed", "HTTP_500"), (failure.AboutId, failure.Merchant, failure.EventType, failure.LastError));
        sender.Fail = false;
        using var retried = await reviewer.PostAsync(new Uri($"/v1/review/webhooks/{failure.EventId}/retry", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        var deliveries = await reviewer.GetFromJsonAsync<List<WebhookDeliveryResponse>>($"/v1/review/payout-destinations/{destination.DestinationId}/webhooks");
        Assert.Equal("Delivered", Assert.Single(deliveries!).Status);
    }

    [Fact]
    public async Task ConsolePage_CanBeTurnedOff()
    {
        using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("Gateway:Review:ConsoleEnabled", "false"));
        using var browser = host.CreateClient();

        using var response = await browser.GetAsync(new Uri("/review", UriKind.Relative));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task FailedNotifications_AreListedForReviewers_AndCanBeSentAgain()
    {
        var sender = new SwitchableSender();
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Gateway:Webhooks:MaxAttempts", "1");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookUrl", "https://merchant.example/hooks");
            builder.UseSetting("Gateway:ApiKeys:Clients:0:WebhookSecret", "test-only-merchant-webhook-secret-0123456789");
            builder.ConfigureTestServices(services => services.AddSingleton<IWebhookSender>(sender));
        });
        var (merchantA, merchantB, reviewer) = await ClientsAsync(host);
        var withWebhook = await ApiFlows.CreateOrderAsync(merchantA);
        var withoutWebhook = await ApiFlows.CreateOrderAsync(merchantB); // client-b has no webhook: not a failure
        var dispatcher = host.Services.GetRequiredService<MerchantWebhookDispatcher>();
        while (await dispatcher.DispatchDueAsync(CancellationToken.None) > 0)
        {
        }

        var failed = await reviewer.GetFromJsonAsync<List<FailedDeliveryResponse>>("/v1/review/webhooks/failed");
        var orderFailure = Assert.Single(failed!, delivery => delivery.About == "payment_order");
        Assert.Equal((withWebhook.OrderId, "client-a", "HTTP_500", 1), (orderFailure.AboutId, orderFailure.Merchant, orderFailure.LastError, orderFailure.Attempts));
        Assert.DoesNotContain(failed!, delivery => delivery.AboutId == withoutWebhook.OrderId);
        using var merchantLooks = await merchantA.GetAsync(new Uri("/v1/review/webhooks/failed", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Forbidden, merchantLooks.StatusCode);

        sender.Fail = false; // the merchant fixed its endpoint
        using var retried = await reviewer.PostAsync(new Uri($"/v1/review/webhooks/{orderFailure.EventId}/retry", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        Assert.DoesNotContain((await reviewer.GetFromJsonAsync<List<FailedDeliveryResponse>>("/v1/review/webhooks/failed"))!, d => d.EventId == orderFailure.EventId);
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        var deliveries = await reviewer.GetFromJsonAsync<List<WebhookDeliveryResponse>>($"/v1/review/orders/{withWebhook.OrderId}/webhooks");
        Assert.Equal("Delivered", Assert.Single(deliveries!).Status);

        using var again = await reviewer.PostAsync(new Uri($"/v1/review/webhooks/{orderFailure.EventId}/retry", UriKind.Relative), null);
        Assert.Equal("DELIVERY_NOT_FAILED", (await again.Content.ReadFromJsonAsync<ErrorResponse>())!.Error.Code);
    }

    [Fact]
    public async Task FrozenPayments_AreListedUntilReleased()
    {
        using var host = factory.WithWebHostBuilder(_ => { });
        var (merchant, _, reviewer) = await ClientsAsync(host);
        var order = await ApiFlows.CreateOrderAsync(merchant, reviewer, SandboxWalletScreening.HighRiskAddress);
        await ApiFlows.PostAsync<OrderResponse>(merchant, $"/v1/sandbox/orders/{order.OrderId}/pay", new { });
        await ApiFlows.PostAsync<ReviewOrderResponse>(reviewer, $"/v1/review/orders/{order.OrderId}/reject", new { reason = "Linked to fraud." });
        await ApiFlows.PostAsync<ReviewOrderResponse>(reviewer, $"/v1/review/orders/{order.OrderId}/freeze", new { reason = "Reported.", reportReference = "STR-31" });

        var frozen = await reviewer.GetFromJsonAsync<List<ReviewQueueItemResponse>>("/v1/review/frozen");
        var item = Assert.Single(frozen!, entry => entry.OrderId == order.OrderId);
        Assert.Equal(("Frozen", "STR-31", false), (item.Status, item.ReportReference, item.Overdue));

        await ApiFlows.PostAsync<ReviewOrderResponse>(reviewer, $"/v1/review/orders/{order.OrderId}/release", new { reason = "Release instructed." });
        Assert.DoesNotContain((await reviewer.GetFromJsonAsync<List<ReviewQueueItemResponse>>("/v1/review/frozen"))!, entry => entry.OrderId == order.OrderId);
    }

    private static async Task<(HttpClient MerchantA, HttpClient MerchantB, HttpClient Reviewer)> ClientsAsync(WebApplicationFactory<Program> host)
    {
        static HttpClient With(WebApplicationFactory<Program> host, string key)
        {
            var client = host.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            return client;
        }

        return (With(host, GatewayApiFactory.ClientAKey), With(host, GatewayApiFactory.ClientBKey), await host.SignInReviewerAsync());
    }

    [GeneratedRegex("'nonce-([^']+)'")]
    private static partial Regex NonceInPolicy();

    [GeneratedRegex(@"([A-Za-z_]+): \[?'")]
    private static partial Regex TableKey();

    /// <summary>The part of the page's script that shows card disputes, from their first comment to the one that starts the refunds.</summary>
    private static string DisputeCode(string page)
    {
        var script = page[page.IndexOf("<script nonce", StringComparison.Ordinal)..];
        return script[script.IndexOf("// Card disputes.", StringComparison.Ordinal)..script.IndexOf("// Refunds merchants asked for", StringComparison.Ordinal)];
    }

    private static int Occurrences(string text, string part) => text.Split(part).Length - 1;

    /// <summary>The object the page's script keeps in the constant <paramref name="name"/>, from "const name = {" to its closing "};".</summary>
    private static string Table(string page, string name)
    {
        var start = page.IndexOf($"const {name} = {{", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The page has no table called {name}.");
        return page[start..page.IndexOf("};", start, StringComparison.Ordinal)];
    }

    /// <summary>The names a table of the page's script words, in order.</summary>
    private static List<string> Keys(string table) => [.. TableKey().Matches(table).Select(match => match.Groups[1].Value).Order()];

    /// <summary>A table of the page's script names exactly <paramref name="expected"/>, each in the words given.</summary>
    private static void AssertWorded(string table, params (string Name, string Words)[] expected)
    {
        Assert.Equal(expected.Select(item => item.Name).Order(), Keys(table));
        foreach (var (name, words) in expected)
        {
            Assert.Contains($"{name}: '{words}'", table, StringComparison.Ordinal);
        }
    }

    private sealed class SwitchableSender : IWebhookSender
    {
        public bool Fail { get; set; } = true;

        public Task<WebhookDeliveryResult> SendAsync(
            Uri url, bool onTheInternetOnly, Guid eventId, string body, string signature, CancellationToken cancellationToken) =>
            Task.FromResult(Fail ? WebhookDeliveryResult.Failed("HTTP_500") : WebhookDeliveryResult.Success);
    }
}
