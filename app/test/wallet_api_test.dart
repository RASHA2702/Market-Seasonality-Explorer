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

  test('Signing up asks for a code, and the code opens the wallet', () async {
    final sent = await gateway.api.signUp('Noor@example.com', noorsPassword);

    expect((sent.sentTo, sent.worksUntil), (noor, DateTime.utc(2026, 12, 28, 9, 12)));
    expect(sent.testMail!.subject, 'Your code to open a wallet');
    expect(sent.testMail!.text, startsWith('Your code is ${gateway.code}. It works for 10 minutes.'));
    expect(gateway.whoHas(noor), isNull, reason: 'the code did not come back yet');

    final opened = await gateway.api.enterCode(sent.ticket, gateway.code);

    expect((opened.token, opened.idle), ('token 1', const Duration(minutes: 30)));
    expect('${opened.wallet.balance}', '₹0.00');
    expect('${opened.wallet.mostItMayHold}', '₹2,00,000.00');
    expect((opened.wallet.person.email, opened.wallet.person.hurdle), (noor, Hurdle.noPapers));
    final [asking, entering] = gateway.asked;
    expect('${asking.method} ${asking.url}', 'POST https://gateway.example/v1/wallet/sign-up');
    expect(jsonDecode(asking.body), {'email': 'Noor@example.com', 'password': noorsPassword});
    expect('${entering.method} ${entering.url}', 'POST https://gateway.example/v1/wallet/session');
    expect(jsonDecode(entering.body), {'ticket': 'ticket 1', 'code': gateway.code});
    for (final request in gateway.asked) {
      expect(request.headers.keys.map((name) => name.toLowerCase()), isNot(contains('authorization')));
    }
  });

  test('Somebody with a wallet signs in with a code as well', () async {
    final sent = await gateway.api.signIn('maya@example.com', 'a long walk in Goa');

    expect(sent.testMail!.subject, 'Your code to sign in to your wallet');
    expect('${gateway.asked.single.method} ${gateway.asked.single.url}', 'POST https://gateway.example/v1/wallet/sign-in');
    final person = (await gateway.api.enterCode(sent.ticket, gateway.code)).wallet.person;
    expect((person.email, person.hurdle, person.name), ('maya@example.com', null, 'Anna Testperson'));
    expect((person.passport, person.visa, person.visaUntil), ('0001', '0030', DateTime(2027, 1, 27)));
  });

  test('Where mails are really sent, there is none to show', () async {
    gateway.answerOnceWith = PretendGateway.json({
      'ticket': 'ticket 1',
      'sentTo': noor,
      'expiresAt': '2026-12-28T09:12:00Z',
      'testMail': null,
    });

    expect((await gateway.api.signUp(noor, noorsPassword)).testMail, isNull);
  });

  test('A wrong password is a refusal, and not the end of a session', () async {
    for (final asking in [
      gateway.api.signIn('maya@example.com', 'not that one'),
      gateway.api.freezeWithoutSigningIn('maya@example.com', 'not that one'),
    ]) {
      await expectLater(asking, throwsA(isA<Refused>().having((refused) => refused.code, 'code', 'SIGN_IN_FAILED')));
    }
    expect(gateway.maya.frozenByYouAt, isNull);
  });

  test('A passport and a visa go to the gateway, and of them the last characters come back', () async {
    final sent = await gateway.api.signUp(noor, noorsPassword);
    final token = (await gateway.api.enterCode(sent.ticket, gateway.code)).token;

    await gateway.api.sendPapers(token, passport: 'TEST45671', visa: 'VISA00012');

    final asked = gateway.asked.last;
    expect('${asked.method} ${asked.url.path}', 'POST /v1/wallet/papers');
    expect(asked.headers['Authorization'], 'Bearer token 1');
    expect(jsonDecode(asked.body), {'passportNumber': 'TEST45671', 'visaNumber': 'VISA00012'});
    final person = (await gateway.api.wallet(token)).person;
    expect((person.hurdle, person.passport, person.visa, person.name), (Hurdle.underReview, '5671', '0012', null));
  });

  test('Freezing signs everybody out, and unfreezing is for whoever signs in again', () async {
    final token = await gateway.tokenForMaya();

    await gateway.api.freeze(token);

    expect('${gateway.asked.single.method} ${gateway.asked.single.url.path}', 'POST /v1/wallet/freeze');
    await expectLater(gateway.api.wallet(token), throwsA(isA<SessionOver>()));
    final again = await gateway.tokenForMaya();
    expect((await gateway.api.wallet(again)).person.hurdle, Hurdle.frozen);
    await gateway.api.unfreeze(again);
    expect('${gateway.asked.last.method} ${gateway.asked.last.url.path}', 'POST /v1/wallet/unfreeze');
    expect((await gateway.api.wallet(again)).person.hurdle, isNull);

    await gateway.api.freezeWithoutSigningIn('maya@example.com', 'a long walk in Goa');
    expect(gateway.asked.last.url.path, '/v1/wallet/emergency-freeze');
    expect(jsonDecode(gateway.asked.last.body), {'email': 'maya@example.com', 'password': 'a long walk in Goa'});
    await expectLater(gateway.api.wallet(again), throwsA(isA<SessionOver>()));
  });

  test('What stands in the way of money is what has to go first', () async {
    final token = await gateway.tokenForMaya();
    final (staffFroze, theyFroze) = (DateTime.utc(2026, 12, 27, 18), DateTime.utc(2026, 12, 28, 8));
    Future<(Hurdle?, DateTime?)> hurdle({required String status, DateTime? byUs, DateTime? byYou}) async {
      gateway.maya
        ..status = status
        ..frozenByUsAt = byUs
        ..frozenByYouAt = byYou;
      final person = (await gateway.api.wallet(token)).person;
      return (person.hurdle, person.frozenAt);
    }

    expect(await hurdle(status: 'Approved', byUs: staffFroze, byYou: theyFroze), (Hurdle.frozenByStaff, staffFroze));
    expect(await hurdle(status: 'NoPapers', byYou: theyFroze), (Hurdle.frozen, theyFroze));
    for (final (status, expected) in const [
      ('NoPapers', Hurdle.noPapers),
      ('UnderReview', Hurdle.underReview),
      ('NotAccepted', Hurdle.notAccepted),
      ('VisaOver', Hurdle.visaOver),
      ('Approved', null),
    ]) {
      expect(await hurdle(status: status), (expected, null), reason: status);
    }
    expect(
      [
        for (final hurdle in Hurdle.values)
          if (hurdle.needsPapers) hurdle,
      ],
      [Hurdle.noPapers, Hurdle.notAccepted, Hurdle.visaOver],
    );
  });

  test('Adding and paying send the amount as text, so that nothing rounds it, with the key and the token', () async {
    final token = await gateway.tokenForMaya();

    final added = await gateway.api.addMoney(token, const Money(Money.rupee, 10000010), key: 'one');
    final paid = await gateway.api.pay(token, 'Asha’s Tea Stall', const Money(Money.rupee, 2050), key: 'two');

    final [adding, paying] = gateway.asked;
    expect(adding.body, '{"amount":"100000.10"}');
    expect(jsonDecode(paying.body), {'shop': 'Asha’s Tea Stall', 'amount': '20.50'});
    for (final (request, key) in [(adding, 'one'), (paying, 'two')]) {
      expect(request.headers['Authorization'], 'Bearer token 1');
      expect(request.headers['Idempotency-Key'], key);
      expect(request.headers['Content-Type'], startsWith('application/json'));
    }
    expect((added.number, added.kind, '${added.amount}', added.description), (1, MovementKind.added, '₹1,00,000.10', 'Test money'));
    expect((paid.number, paid.kind, '${paid.amount}', paid.description), (2, MovementKind.paid, '₹20.50', 'Asha’s Tea Stall'));
    expect(paid.at, DateTime.utc(2026, 12, 28, 9, 2));
    expect('${(await gateway.api.wallet(token)).balance}', '₹99,979.60');
  });

  test('The statement comes in parts, the latest first', () async {
    gateway = PretendGateway(pageSize: 2);
    final token = await gateway.tokenForMaya();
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

  test('Money that went back to a card is neither a payment nor money that was added', () async {
    final token = await gateway.tokenForMaya();
    gateway
      ..moveElsewhere(500, description: 'Visa ····0000')
      ..moveElsewhere(-500, description: 'Visa ····0000', kind: 'SentBack');

    final movements = (await gateway.api.movements(token)).movements;

    expect([for (final movement in movements) movement.kind], [MovementKind.sentBack, MovementKind.added]);
    expect('${movements.first.amount}', '₹5.00');
  });

  test('After a session is ended, the token opens nothing', () async {
    final token = await gateway.tokenForMaya();

    await gateway.api.endSession(token);

    await expectLater(gateway.api.wallet(token), throwsA(isA<SessionOver>()));
    expect(gateway.asksFor('DELETE', '/v1/wallet/session').single.headers['Authorization'], 'Bearer token 1');
  });

  test('A refusal says why, and that nothing happened', () async {
    final token = await gateway.tokenForMaya();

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
    const rules = {'NOT_ENOUGH_MONEY', 'WALLET_FULL', 'WALLET_FROZEN', 'PAPERS_NOT_APPROVED', 'VISA_OVER'};
    final settle = {
      for (final code in [...rules, 'WALLET_BUSY', 'TOO_MANY_REQUESTS', 'INVALID_AMOUNT', ''])
        if (Refused(code).settlesEarlierTries) code,
    };
    expect(settle, rules);
  });

  test('Without an answer that can be understood, the app does not claim to know what happened', () async {
    final token = await gateway.tokenForMaya();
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

    const person = {'email': 'maya@example.com', 'status': 'Approved'};
    const balances = [
      {'asset': 'INR', 'amount': '5.00'},
    ];
    http.Response wallet({Object? balances = balances, Object? person = person}) => PretendGateway.json({
      'balances': balances,
      'mostItMayHold': {'asset': 'INR', 'amount': '200000.00'},
      'person': person,
    });
    gateway.answerOnceWith = wallet();
    expect((await gateway.api.wallet(token)).balance, five, reason: 'this one can be understood');
    for (final answer in [
      wallet(balances: null),
      wallet(balances: const <Object>[]),
      wallet(balances: '5.00'),
      wallet(balances: [...balances, ...balances]), // one of them would have to be left out
      wallet(person: null),
      wallet(person: {...person, 'email': null}),
      wallet(person: {...person, 'status': 'Resting'}), // a gateway that is newer than the app
      wallet(person: {...person, 'visaUntil': 'soon'}),
    ]) {
      gateway.answerOnceWith = answer;
      await expectLater(gateway.api.wallet(token), throwsA(isA<NoAnswer>()), reason: answer.body);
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
      await expectLater(silent.wallet('token 1'), throwsA(isA<NoAnswer>()));
    }
    expect(WalletApi(Uri.parse('https://gateway.example/'), http.Client()).patience, const Duration(seconds: 20));
  });

  test('What still fits in is never less than nothing, even if the limit was lowered', () {
    const most = Money(Money.rupee, 1000);
    Wallet holding(int units) => Wallet(
      person: const Person(email: 'maya@example.com'),
      balance: Money(Money.rupee, units),
      mostItMayHold: most,
    );

    expect(holding(400).room, const Money(Money.rupee, 600));
    expect(holding(1000).room, const Money(Money.rupee, 0));
    expect(holding(1500).room, const Money(Money.rupee, 0));
  });
}
