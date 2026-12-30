import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/card_details.dart';
import 'package:wallet_app/data/card_money.dart';
import 'package:wallet_app/data/money.dart';
import 'package:wallet_app/data/wallet_api.dart';

import 'pretend_cards.dart';
import 'pretend_gateway.dart';

CardDetails card(String number) => CardDetails(number: number, month: 12, year: 2029, securityCode: '123');

/// Money that goes from somebody's card into their wallet, and back: what the app asks the gateway, and what it understands of the answers.
void main() {
  late PretendGateway gateway;
  late String token;
  setUp(() async {
    gateway = PretendGateway();
    token = await gateway.tokenForMaya();
  });

  Future<TopUp> offer(int rupees, String currency) => gateway.api.offerTopUp(token, Money(Money.rupee, rupees * 100), currency);

  test('Before somebody adds money they can know how much they can add, and what we take for it', () async {
    final terms = await gateway.api.topUpTerms(token);

    expect('${gateway.asked.single.method} ${gateway.asked.single.url.path}', 'GET /v1/wallet/top-ups/terms');
    expect(gateway.asked.single.headers['Authorization'], 'Bearer token 1');
    expect(terms.currencies, ['USD', 'GBP', 'EUR', 'AUD', 'CAD']);
    expect(
      ['${terms.leastAtOnce}', '${terms.mostNow}', '${terms.mostInAMonth}', '${terms.addedThisMonth}'],
      ['₹500.00', '₹2,00,000.00', '₹2,00,000.00', '₹0.00'],
    );
    expect((terms.feePercent, terms.taxPercent, terms.testBankCode), ('2', '18', '123456'));
    expect(terms.testCards, hasLength(6));
    expect(terms.testCards.first, (number: british, meaning: 'From the United Kingdom: approved at once'));
  });

  test('What was added this month counts, and what is in the wallet', () async {
    gateway.cards.mostInAMonth = const Money(Money.rupee, 300000);
    final added = await offer(1000, 'USD');
    await gateway.api.payByCard(token, added.id, card(american));

    final terms = await gateway.api.topUpTerms(token);

    expect(['${terms.mostNow}', '${terms.mostInAMonth}', '${terms.addedThisMonth}'], ['₹2,000.00', '₹3,000.00', '₹1,000.00']);
  });

  test('A share is written no longer than it has to be', () async {
    const rupee = {'asset': 'INR', 'amount': '500.00'};
    for (final (sent, written) in const [
      ('2.00', '2'),
      ('2.50', '2.5'),
      ('2.05', '2.05'),
      ('0.00', '0'),
      ('10.00', '10'),
      ('100', '100'),
      ('20', '20'),
    ]) {
      gateway.answerOnceWith = PretendGateway.json({
        'currencies': ['USD'],
        'leastAtOnce': rupee,
        'mostNow': rupee,
        'mostInAMonth': rupee,
        'addedThisMonth': rupee,
        'feePercent': sent,
        'taxPercent': sent,
        'test': {'cards': <Object>[], 'bankCode': '1'},
      });
      final terms = await gateway.api.topUpTerms(token);
      expect((terms.feePercent, terms.taxPercent), (written, written), reason: sent);
    }
  });

  test('What it costs is asked with an amount and a currency, and nobody has agreed to anything then', () async {
    final asked = await offer(5000, 'USD');

    final request = gateway.asked.single;
    expect('${request.method} ${request.url.path}', 'POST /v1/wallet/top-ups');
    expect(request.headers['Authorization'], 'Bearer token 1');
    expect(jsonDecode(request.body), {'amount': '5000.00', 'currency': 'USD'});
    expect(asked.status, TopUpStatus.offered);
    expect(
      ['${asked.amount}', '${asked.fee}', '${asked.tax}', '${asked.total}', '${asked.rate}', '${asked.charged}'],
      ['₹5,000.00', '₹100.00', '₹18.00', '₹5,118.00', '₹83.8983', 'USD 61.01'],
    );
    expect(asked.heldUntil, DateTime.utc(2026, 12, 28, 9, 12));
    expect((asked.card, asked.answerBy, asked.triesLeft, asked.why), (null, null, null, null));
    expect((await gateway.api.wallet(token)).topUps, isEmpty);
  });

  test('A card pays for what was offered, and the money is in the wallet', () async {
    final asked = await offer(5000, 'USD');

    final paid = await gateway.api.payByCard(token, asked.id, card(american));

    final request = gateway.asked.last;
    expect('${request.method} ${request.url.path}', 'POST /v1/wallet/top-ups/${asked.id}/card');
    expect(request.headers['Authorization'], 'Bearer token 1');
    expect(jsonDecode(request.body), {'number': american, 'expiryMonth': 12, 'expiryYear': 2029, 'securityCode': '123'});
    expect((paid.id, paid.status, paid.card, paid.triesLeft), (asked.id, TopUpStatus.added, 'Visa ····0001', null));
    expect('${(await gateway.api.wallet(token)).balance}', '₹5,000.00');
    final movement = (await gateway.api.movements(token)).movements.single;
    expect((movement.kind, movement.description, '${movement.amount}'), (MovementKind.added, 'Visa ····0001', '₹5,000.00'));
  });

  test('A bank that wants a code says until when, and how often it can still be tried', () async {
    final asked = await offer(2000, 'EUR');
    final waiting = await gateway.api.payByCard(token, asked.id, card(german));
    expect((waiting.status, waiting.card, waiting.triesLeft), (TopUpStatus.awaitingCode, 'Visa ····3184', 3));
    expect(waiting.answerBy, DateTime.utc(2026, 12, 28, 9, 7));
    final told = (await gateway.api.wallet(token)).topUps.single;
    expect((told.id, told.status, told.triesLeft), (asked.id, TopUpStatus.awaitingCode, 3));

    final wrong = await gateway.api.enterBankCode(token, asked.id, '111111');
    expect((wrong.status, wrong.triesLeft), (TopUpStatus.awaitingCode, 2));
    final right = await gateway.api.enterBankCode(token, asked.id, '123456');

    expect(right.status, TopUpStatus.added);
    final request = gateway.asked.last;
    expect('${request.method} ${request.url.path}', 'POST /v1/wallet/top-ups/${asked.id}/code');
    expect(jsonDecode(request.body), {'code': '123456'});
    expect((await gateway.api.wallet(token)).topUps, isEmpty, reason: 'it is among the movements now');
  });

  test('It can be looked how far a payment has got', () async {
    gateway.cards.slow = true;
    final asked = await offer(1000, 'GBP');
    expect((await gateway.api.payByCard(token, asked.id, card(british))).status, TopUpStatus.underWay);
    gateway.cards.arrive(gateway.maya);

    expect((await gateway.api.topUp(token, asked.id)).status, TopUpStatus.added);

    expect('${gateway.asked.last.method} ${gateway.asked.last.url.path}', 'GET /v1/wallet/top-ups/${asked.id}');
  });

  test('Every state is told apart, and why money did not get in is always said', () async {
    final asked = await offer(1000, 'GBP');
    await gateway.api.payByCard(token, asked.id, card(german));
    final kept = jsonDecode(jsonEncode(gateway.cards.news(gateway.maya)['topUps'])) as List<dynamic>;
    final full = {
      ...kept.single as Map<String, dynamic>,
      'reason': {'code': 'TIMED_OUT', 'message': 'Your bank did not agree in time.'},
    };
    Future<TopUp> read(Map<String, Object?> answer) {
      gateway.answerOnceWith = PretendGateway.json(answer);
      return gateway.api.topUp(token, asked.id);
    }

    for (final (name, status, isLost, cameToNothing) in const [
      ('Offered', TopUpStatus.offered, false, false),
      ('UnderWay', TopUpStatus.underWay, false, false),
      ('AwaitingCode', TopUpStatus.awaitingCode, false, false),
      ('Added', TopUpStatus.added, false, false),
      ('NotTaken', TopUpStatus.notTaken, true, true),
      ('Returning', TopUpStatus.returning, true, false),
      ('Returned', TopUpStatus.returned, true, true),
    ]) {
      final topUp = await read({...full, 'status': name});
      expect((topUp.status, status.isLost, status.cameToNothing), (status, isLost, cameToNothing), reason: name);
      expect(topUp.why, isLost ? 'Your bank did not agree in time.' : isNull, reason: name);
      expect(topUp.card, status == TopUpStatus.offered ? isNull : 'Visa ····3184', reason: name);
      if (isLost) {
        await expectLater(read({...full, 'status': name, 'reason': null}), throwsA(isA<NoAnswer>()), reason: '$name without a reason');
      }
      if (status != TopUpStatus.offered) {
        await expectLater(read({...full, 'status': name, 'card': null}), throwsA(isA<NoAnswer>()), reason: '$name without a card');
      }
    }
    await expectLater(read({...full, 'status': 'Resting'}), throwsA(isA<NoAnswer>()));
    await expectLater(read({...full, 'charged': '9.61'}), throwsA(isA<NoAnswer>()));
  });

  test('What is left goes back to the cards it came from, and each card gets its own currency', () async {
    for (final (rupees, currency, number) in [(1000, 'USD', american), (2000, 'EUR', german)]) {
      final asked = await offer(rupees, currency);
      await gateway.api.payByCard(token, asked.id, card(number));
      await gateway.api.enterBankCode(token, asked.id, '123456');
    }
    gateway.moveElsewhere(30000);
    gateway.asked.clear();

    final offered = await gateway.api.offerSendBack(token);

    expect('${gateway.asked.single.method} ${gateway.asked.single.url.path}', 'POST /v1/wallet/send-backs');
    expect(gateway.asked.single.headers['Authorization'], 'Bearer token 1');
    expect((offered.isDone, '${offered.total}', '${offered.stays}'), (false, '₹3,000.00', '₹300.00'));
    expect(offered.heldUntil, DateTime.utc(2026, 12, 28, 9, 12));
    expect(
      [for (final part in offered.parts) '${part.card}: ${part.amount} at ${part.rate} is ${part.returned}'],
      ['Visa ····3184: ₹2,000.00 at ₹92.4407 is EUR 21.63', 'Visa ····0001: ₹1,000.00 at ₹85.5933 is USD 11.68'],
    );
    expect('${(await gateway.api.wallet(token)).balance}', '₹3,300.00', reason: 'nobody has agreed to it');

    final sent = await gateway.api.sendBack(token, offered.id);

    expect('${gateway.asked.last.method} ${gateway.asked.last.url.path}', 'POST /v1/wallet/send-backs/${offered.id}/confirm');
    expect((sent.isDone, '${sent.total}', sent.stays), (true, '₹3,000.00', null));
    final wallet = await gateway.api.wallet(token);
    expect('${wallet.balance}', '₹300.00');
    expect(wallet.sentBack, isEmpty, reason: 'the cards have it');
  });

  test('What has not got to a card yet is told with the wallet', () async {
    final asked = await offer(1000, 'GBP');
    await gateway.api.payByCard(token, asked.id, card(british));
    gateway.cards.slow = true;
    final offered = await gateway.api.offerSendBack(token);
    final sent = await gateway.api.sendBack(token, offered.id);

    expect(sent.isDone, isFalse);
    final part = (await gateway.api.wallet(token)).sentBack.single;
    expect((part.card, '${part.amount}', '${part.returned}'), ('Visa ····0000', '₹1,000.00', 'GBP 9.19'));
    gateway.answerOnceWith = PretendGateway.json({
      'offerId': offered.id,
      'status': 'Lost',
      'total': {'asset': 'INR', 'amount': '1000.00'},
      'stays': null,
      'heldUntil': '2026-12-28T09:12:00Z',
      'parts': <Object>[],
    });
    await expectLater(gateway.api.sendBack(token, offered.id), throwsA(isA<NoAnswer>()));
  });

  test('With nothing to send back there is no offer', () async {
    gateway.moveElsewhere(30000);

    await expectLater(
      gateway.api.offerSendBack(token),
      throwsA(isA<Refused>().having((refused) => refused.code, 'code', 'NOTHING_TO_SEND_BACK')),
    );
  });
}
