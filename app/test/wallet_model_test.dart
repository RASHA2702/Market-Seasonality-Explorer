import 'dart:async';

import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/money.dart';
import 'package:wallet_app/data/wallet_api.dart';
import 'package:wallet_app/data/wallet_model.dart';

import 'pretend_gateway.dart';

Money rupees(int amount) => Money(Money.rupee, amount * 100);

void main() {
  late PretendGateway gateway;
  late WalletModel model;
  setUp(() {
    gateway = PretendGateway();
    model = gateway.model;
  });

  /// All that the model says, in one line: the balance, the numbers of the movements, and what else there is to say.
  String state() => [
    model.wallet == null ? 'no wallet' : '${model.wallet!.balance}',
    for (final movement in model.movements) '#${movement.number}',
    if (model.hasEarlier) 'and earlier',
    if (model.fresh case final fresh?) 'new #$fresh',
    if (model.ended) 'over',
    if (model.busy) 'busy',
    if (model.behind) 'behind',
    if (model.problem case final problem?) '${problem.runtimeType}',
  ].join(' ');

  test('A wallet is opened once, however often it is asked for', () async {
    expect(state(), 'no wallet');

    final opening = model.open();
    expect(state(), 'no wallet busy');
    await Future.wait([opening, model.open()]);
    await model.open();

    expect(gateway.asksFor('POST', '/v1/sandbox/wallets'), hasLength(1));
    expect(state(), '₹0.00');
    expect(model.wallet!.holder, 'Test visitor 0001');
  });

  test('Without an answer there is no wallet yet, and it can be tried again', () async {
    gateway.offline = true;
    await model.open();
    expect(state(), 'no wallet NoAnswer');

    gateway.offline = false;
    await model.open();
    expect(state(), '₹0.00');
  });

  test('After money moved, the balance and the list are read again', () async {
    await model.open();

    await model.move(MoneyRequest.add(rupees(500)));
    expect(state(), '₹500.00 #1 new #1');

    await model.move(MoneyRequest.pay('Asha’s Tea Stall', rupees(20)));
    expect(state(), '₹480.00 #2 #1 new #2');
    expect(model.movements.first.description, 'Asha’s Tea Stall');
  });

  test('A refusal goes to who asked, and changes nothing', () async {
    await model.open();
    await model.move(MoneyRequest.add(rupees(10)));

    await expectLater(model.move(MoneyRequest.pay('Asha’s Tea Stall', rupees(20))), throwsA(isA<Refused>()));

    expect(state(), '₹10.00 #1 new #1');
  });

  test('Asked again after its answer was lost, a payment is made once', () async {
    await model.open();
    await model.move(MoneyRequest.add(rupees(500)));
    final payment = MoneyRequest.pay('Asha’s Tea Stall', rupees(20));

    gateway.loseNextAnswer = true;
    await expectLater(model.move(payment), throwsA(isA<NoAnswer>()));
    expect(state(), '₹500.00 #1 new #1 behind', reason: 'the app does not know yet');
    await model.move(payment);

    expect(state(), '₹480.00 #2 #1 new #2');
    final sent = gateway.asksFor('POST', '/v1/sandbox/wallet/payments').map((request) => request.headers['Idempotency-Key']).toSet();
    expect(sent, {payment.key});
  });

  test('Every request has a key of its own that nobody can guess', () {
    final keys = {for (var i = 0; i < 200; i++) MoneyRequest.add(rupees(1)).key};
    expect(keys, hasLength(200));
    expect(keys.every(RegExp(r'^[0-9a-f]{32}$').hasMatch), isTrue);
    final bytes = {for (final key in keys) ...RegExp('..').allMatches(key).map((byte) => byte[0])};
    expect(bytes.length, greaterThan(200), reason: 'any of the 256 there are is as likely as the others');
  });

  test('If the wallet cannot be read after money moved, the app says that what it shows may be old', () async {
    await model.open();
    await model.move(MoneyRequest.add(rupees(500)));

    gateway.answersLeft = 1;
    await model.move(MoneyRequest.add(rupees(100)));
    expect(state(), '₹500.00 #1 new #2 behind NoAnswer');

    gateway
      ..answersLeft = null
      ..offline = false;
    await model.refresh();
    expect(state(), '₹600.00 #2 #1 new #2');
  });

  test('A payment is always in what is read after it, even while the wallet was being read', () async {
    await model.open();
    await model.move(MoneyRequest.add(rupees(500)));

    final reading = model.refresh();
    final paying = model.move(MoneyRequest.pay('Asha’s Tea Stall', rupees(20)));
    await Future.wait([reading, paying]);

    expect(state(), '₹480.00 #2 #1 new #2');
  });

  test('From when money is sent until the wallet was read after it, the wallet may lack it', () async {
    await model.open();
    final held = gateway.holdNextAnswer = Completer<void>();

    final adding = model.move(MoneyRequest.add(rupees(500)));
    expect(state(), '₹0.00 behind');
    final reading = model.refresh();
    await pumpEventQueue();
    expect(state(), '₹0.00 busy behind', reason: 'what is asked for after it waits for it');
    held.complete();
    await Future.wait([adding, reading]);

    expect(state(), '₹500.00 #1 new #1');
  });

  test('Reading the wallet does not settle what is still being sent', () async {
    await model.open();
    final slow = gateway.holdNextAnswer = Completer<void>();
    final readings = [model.refresh(), model.refresh()];
    await pumpEventQueue();
    final held = gateway.holdNextAnswer = Completer<void>();
    final adding = model.move(MoneyRequest.add(rupees(500)));
    await pumpEventQueue();

    slow.complete();
    await Future.wait(readings);
    expect(state(), '₹500.00 #1 behind', reason: 'the second reading began while the money was being sent');

    held.complete();
    await adding;
    expect(state(), '₹500.00 #1 new #1');
  });

  test('What was read before the money was sent does not settle it', () async {
    await model.open();
    final slow = gateway.holdNextAnswer = Completer<void>();
    final reading = model.refresh();
    await pumpEventQueue();
    gateway.loseNextAnswer = true;
    await expectLater(model.move(MoneyRequest.add(rupees(500))), throwsA(isA<NoAnswer>()));

    slow.complete();
    await reading;
    expect(state(), '₹0.00 behind', reason: 'the wallet was read before');

    await model.refresh();
    expect(state(), '₹500.00 #1');
  });

  test('A refusal says nothing about an earlier try without an answer', () async {
    await model.open();
    await model.move(MoneyRequest.add(rupees(500)));
    final payment = MoneyRequest.pay('Asha’s Tea Stall', rupees(20));
    gateway.loseNextAnswer = true;
    await expectLater(model.move(payment), throwsA(isA<NoAnswer>()));

    gateway.answerOnceWith = PretendGateway.refusal('TOO_MANY_REQUESTS', 429);
    await expectLater(model.move(payment), throwsA(isA<Refused>()));

    expect(state(), '₹500.00 #1 new #1 behind');
    await model.refresh();
    expect(state(), '₹480.00 #2 #1 new #1');
  });

  test('Earlier movements come below the later ones, until there are no more', () async {
    gateway = PretendGateway(pageSize: 2);
    model = gateway.model;
    await model.open();
    for (var i = 1; i <= 5; i++) {
      gateway.moveElsewhere(i * 100);
    }
    await model.refresh();
    expect(state(), '₹15.00 #5 #4 and earlier');

    await model.showEarlier();
    expect(state(), '₹15.00 #5 #4 #3 #2 and earlier');
    await model.showEarlier();
    expect(state(), '₹15.00 #5 #4 #3 #2 #1');
    final asked = gateway.asked.length;
    await model.showEarlier();
    expect(gateway.asked, hasLength(asked));
  });

  test('The wallet is read once at a time, so that an old answer never replaces a newer one', () async {
    await model.open();
    final slow = gateway.holdNextAnswer = Completer<void>();
    final readings = [model.refresh(), model.refresh()];
    await pumpEventQueue();
    expect(gateway.asksFor('GET', '/v1/wallet'), hasLength(1));

    slow.complete();
    await Future.wait(readings);
    expect(gateway.asksFor('GET', '/v1/wallet'), hasLength(2));
  });

  test('A fault of the app in one request does not stop the next', () async {
    await model.open();
    gateway.moveElsewhere(50000);
    gateway.faultOnce = StateError('This is a fault');
    await expectLater(model.refresh(), throwsStateError);

    await model.refresh();
    expect(state(), '₹500.00 #1');
  });

  test('A wallet the gateway no longer knows is over, and nothing of it stays', () async {
    gateway = PretendGateway(pageSize: 1);
    model = gateway.model;
    await model.open();
    await model.move(MoneyRequest.add(rupees(500)));
    await model.move(MoneyRequest.add(rupees(500)));
    expect(state(), '₹1,000.00 #2 and earlier new #2');
    gateway.forgetEverybody();

    await model.refresh();

    expect(state(), 'no wallet over');
    await model.open();
    expect(state(), '₹0.00');
  });

  test('That a wallet is over also shows when money is moved', () async {
    await model.open();
    gateway.forgetEverybody();

    await expectLater(model.move(MoneyRequest.add(rupees(500))), throwsA(isA<SessionOver>()));

    expect(state(), 'no wallet over');
  });

  test('A wallet that was closed here is not said to be over as well', () async {
    await model.open();
    gateway.forgetEverybody();
    final held = gateway.holdNextAnswer = Completer<void>();
    final adding = model.move(MoneyRequest.add(rupees(500)));
    await pumpEventQueue();
    await model.close();

    held.complete();
    await expectLater(adding, throwsA(isA<SessionOver>()));
    expect(state(), 'no wallet');
  });

  test('Closing a wallet tells the gateway and forgets it, whether or not the gateway answers', () async {
    await model.open();
    await model.close();
    expect(state(), 'no wallet');
    expect(gateway.asksFor('DELETE', '/v1/wallet/session'), hasLength(1));

    await model.open();
    gateway.offline = true;
    await model.refresh();
    expect(state(), '₹0.00 NoAnswer');
    await model.close();
    expect(state(), 'no wallet');

    final asked = gateway.asked.length;
    await model.close();
    await model.refresh();
    await model.showEarlier();
    await model.move(MoneyRequest.add(rupees(500)));
    expect(gateway.asked, hasLength(asked), reason: 'there is nothing to ask about');
    expect(state(), 'no wallet');
  });

  test('An answer that comes after the wallet was closed is not shown', () async {
    await model.open();
    gateway.moveElsewhere(50000);

    final reading = model.refresh();
    await model.close();
    await reading;

    expect(state(), 'no wallet');
  });

  test('Money that was still being sent when the wallet was closed does not trouble the next one', () async {
    await model.open();
    final held = gateway.holdNextAnswer = Completer<void>();
    final adding = model.move(MoneyRequest.add(rupees(500)));
    await pumpEventQueue();
    await model.close();
    expect(state(), 'no wallet');

    final opening = model.open();
    held.complete();
    await Future.wait([adding, opening]);

    expect(state(), '₹0.00');
  });

  test('Whoever listens hears of every change, and nothing after the model is done with', () async {
    final heard = <String>[];
    Future<void> hears(Future<void> Function() work, List<String> states) async {
      heard.clear();
      await work();
      expect(heard, states);
    }

    model.addListener(() => heard.add(state()));
    await hears(model.open, ['no wallet busy', '₹0.00']);
    await hears(() => model.move(MoneyRequest.add(rupees(10))), [
      '₹0.00 behind',
      '₹0.00 behind',
      '₹0.00 new #1 busy behind',
      '₹10.00 #1 new #1',
    ]);
    await hears(() => expectLater(model.move(MoneyRequest.pay('Asha’s Tea Stall', rupees(20))), throwsA(isA<Refused>())), [
      '₹10.00 #1 new #1 behind',
      '₹10.00 #1 new #1',
    ]);
    gateway.forgetEverybody();
    await hears(() => expectLater(model.move(MoneyRequest.add(rupees(10))), throwsA(isA<SessionOver>())), [
      '₹10.00 #1 new #1 behind',
      'no wallet over',
    ]);

    final reading = model.open();
    model.dispose();
    await reading;
  });
}
