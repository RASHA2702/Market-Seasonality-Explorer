import 'dart:async';
import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:wallet_app/data/money.dart';
import 'package:wallet_app/data/wallet_api.dart';

import 'pretend_gateway.dart';

const five = Money(Money.rupee, 500);

void main() {
  late PretendGateway gateway;
  setUp(() => gateway = PretendGateway());

  test('Opening a wallet gives what opens it, whose it is and what is in it', () async {
    final opened = await gateway.api.open();

    expect(opened.token, 'wls_1');
    expect(opened.wallet.holder, 'Test visitor 0001');
    expect('${opened.wallet.balance}', '₹0.00');
    expect('${opened.wallet.mostItMayHold}', '₹2,00,000.00');
    final asked = gateway.asked.single;
    expect('${asked.method} ${asked.url}', 'POST https://gateway.example/v1/sandbox/wallets');
    expect(asked.headers.keys.map((name) => name.toLowerCase()), isNot(contains('authorization')));
  });

  test('Adding and paying send the amount as text, so that nothing rounds it, with the key and the token', () async {
    final token = (await gateway.api.open()).token;

    final added = await gateway.api.addMoney(token, const Money(Money.rupee, 10000010), key: 'one');
    final paid = await gateway.api.pay(token, 'Asha’s Tea Stall', const Money(Money.rupee, 2050), key: 'two');

    final [_, adding, paying] = gateway.asked;
    expect(adding.body, '{"amount":"100000.10"}');
    expect(jsonDecode(paying.body), {'shop': 'Asha’s Tea Stall', 'amount': '20.50'});
    for (final (request, key) in [(adding, 'one'), (paying, 'two')]) {
      expect(request.headers['Authorization'], 'Bearer wls_1');
      expect(request.headers['Idempotency-Key'], key);
      expect(request.headers['Content-Type'], startsWith('application/json'));
    }
    expect((added.number, added.moneyIn, '${added.amount}', added.description), (1, true, '₹1,00,000.10', 'Test money'));
    expect((paid.number, paid.moneyIn, '${paid.amount}', paid.description), (2, false, '₹20.50', 'Asha’s Tea Stall'));
    expect(paid.at, DateTime.utc(2026, 12, 28, 9, 2));
    expect('${(await gateway.api.wallet(token)).balance}', '₹99,979.60');
  });

  test('The statement comes in parts, the latest first', () async {
    gateway = PretendGateway(pageSize: 2);
    final token = (await gateway.api.open()).token;
    for (var i = 0; i < 3; i++) {
      gateway.moveElsewhere(100 + i);
    }

    final latest = await gateway.api.movements(token);
    final earlier = await gateway.api.movements(token, before: latest.next);

    expect([for (final movement in latest.movements) movement.number], [3, 2]);
    expect(latest.next, 2);
    expect([for (final movement in earlier.movements) movement.number], [1]);
    expect(earlier.next, isNull);
    expect(gateway.asked.last.url.query, 'before=2');
  });

  test('After a session is ended, the token opens nothing', () async {
    final token = (await gateway.api.open()).token;

    await gateway.api.endSession(token);

    await expectLater(gateway.api.wallet(token), throwsA(isA<SessionOver>()));
    expect(gateway.asksFor('DELETE', '/v1/wallet/session').single.headers['Authorization'], 'Bearer wls_1');
  });

  test('A refusal says why, and that nothing happened', () async {
    final token = (await gateway.api.open()).token;

    await expectLater(
      gateway.api.pay(token, 'Asha’s Tea Stall', five, key: 'one'),
      throwsA(isA<Refused>().having((refused) => refused.code, 'code', 'NOT_ENOUGH_MONEY')),
    );
    gateway.answerOnceWith = PretendGateway.refusal('WALLET_BUSY', 503);
    await expectLater(
      gateway.api.addMoney(token, five, key: 'two'),
      throwsA(isA<Refused>().having((refused) => refused.code, 'code', 'WALLET_BUSY')),
    );
  });

  test('Only a refusal by the wallet’s own rules says that an earlier try was not done either', () {
    final settle = {
      for (final code in ['NOT_ENOUGH_MONEY', 'WALLET_FULL', 'WALLET_BUSY', 'TOO_MANY_REQUESTS', 'INVALID_AMOUNT', ''])
        if (Refused(code).settlesEarlierTries) code,
    };
    expect(settle, {'NOT_ENOUGH_MONEY', 'WALLET_FULL'});
  });

  test('Without an answer that can be understood, the app does not claim to know what happened', () async {
    final token = (await gateway.api.open()).token;
    const added = {
      'movementId': 'a',
      'number': 1,
      'kind': 'MoneyAdded',
      'asset': 'INR',
      'amount': '5.00',
      'balanceAfter': '5.00',
      'description': 'Test money',
      'at': '2026-12-28T09:02:00Z',
    };
    gateway.answerOnceWith = PretendGateway.json(added, 201);
    expect((await gateway.api.addMoney(token, five, key: 'one')).amount, five, reason: 'this one can be understood');
    final noAnswers = [
      http.Response('<html>502 Bad Gateway</html>', 502),
      http.Response('<html>403 Forbidden</html>', 403),
      http.Response('', 403),
      http.Response('', 500),
      http.Response('{"message":"no code"}', 400),
      http.Response('{"error":"text"}', 422),
      PretendGateway.refusal('INTERNAL_ERROR', 500),
      http.Response('<html>Sign in to this network</html>', 200),
      http.Response('[]', 200),
      http.Response('', 200),
      http.Response('{"number":1}', 201),
      PretendGateway.json(added, 302),
      PretendGateway.json({...added, 'kind': 'Gift'}, 201),
      PretendGateway.json({...added, 'amount': '5,00'}, 201),
    ];
    for (final answer in noAnswers) {
      gateway.answerOnceWith = answer;
      await expectLater(
        gateway.api.addMoney(token, five, key: 'one'),
        throwsA(isA<NoAnswer>()),
        reason: '${answer.statusCode} ${answer.body}',
      );
    }

    for (final balances in [null, const <Object>[], '5.00']) {
      gateway.answerOnceWith = PretendGateway.json({
        'holderName': 'Test visitor 0001',
        'balances': balances,
        'mostItMayHold': {'asset': 'INR', 'amount': '200000.00'},
      });
      await expectLater(gateway.api.wallet(token), throwsA(isA<NoAnswer>()), reason: '$balances');
    }

    gateway.offline = true;
    await expectLater(gateway.api.wallet(token), throwsA(isA<NoAnswer>()));
  });

  test('The app does not wait for an answer for ever, nor for the rest of one', () async {
    final never = StreamController<List<int>>();
    for (final client in [
      MockClient((_) => Completer<http.Response>().future),
      MockClient.streaming((_, _) async => http.StreamedResponse(never.stream, 200)),
    ]) {
      final silent = WalletApi(Uri.parse('https://gateway.example/'), client, patience: const Duration(milliseconds: 20));
      await expectLater(silent.open(), throwsA(isA<NoAnswer>()));
    }
    expect(WalletApi(Uri.parse('https://gateway.example/'), http.Client()).patience, const Duration(seconds: 20));
  });

  test('What still fits in is never less than nothing, even if the limit was lowered', () {
    const most = Money(Money.rupee, 1000);
    Wallet holding(int units) => Wallet(holder: 'Test visitor 0001', balance: Money(Money.rupee, units), mostItMayHold: most);

    expect(holding(400).room, const Money(Money.rupee, 600));
    expect(holding(1000).room, const Money(Money.rupee, 0));
    expect(holding(1500).room, const Money(Money.rupee, 0));
  });
}
