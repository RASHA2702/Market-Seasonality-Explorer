import 'dart:async';

import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/card_details.dart';
import 'package:wallet_app/data/card_money.dart';
import 'package:wallet_app/data/money.dart';
import 'package:wallet_app/data/wallet_api.dart';
import 'package:wallet_app/data/wallet_model.dart';

import 'pretend_cards.dart';
import 'pretend_gateway.dart';

Money rupees(int amount) => Money(Money.rupee, amount * 100);

/// A cup of tea at a test shop.
Payment tea() => Payment('Asha’s Tea Stall', rupees(20));

void main() {
  late PretendGateway gateway;
  late WalletModel model;
  setUp(() {
    gateway = PretendGateway();
    model = gateway.model;
  });

  /// All that the model says, in one line: the balance, what stands in its way, the numbers of the movements, and what else there is to say.
  String state() {
    expect(model.terms == null, model.movements == null, reason: 'they are read together');
    return [
      model.wallet == null ? 'no wallet' : '${model.wallet!.balance}',
      if (model.wallet?.person.hurdle case final hurdle?) hurdle.name,
      if (model.wallet != null && model.movements == null) 'movements unknown',
      for (final movement in model.movements ?? const <Movement>[]) '#${movement.number}',
      if (model.hasEarlier) 'and earlier',
      if (model.fresh.isNotEmpty) 'new ${[for (final number in model.fresh) '#$number'].join(' ')}',
      for (final topUp in model.topUps) '${topUp.amount} ${topUp.status.name}',
      for (final part in model.wallet?.sentBack ?? const <SentBack>[]) '${part.returned} on its way back',
      if (model.signedOut case final why?) 'signed out: ${why.name}',
      if (model.busy) 'busy',
      if (model.behind) 'behind',
      if (model.problem case final problem?) '${problem.runtimeType}',
    ].join(' ');
  }

  /// Maya has signed in, and has this many rupees that came in another way than here.
  Future<void> mayaHas(int amount) async {
    gateway.moveElsewhere(amount * 100);
    await gateway.letMayaIn();
  }

  /// Has a card of whoever is signed in pay for this many rupees, as far as it can without a code.
  Future<TopUp> addWith(String number, {int rupees = 1000}) async =>
      model.payByCard(await model.offerTopUp(Money(Money.rupee, rupees * 100), 'USD'), _card(number));

  test('The code from the mail opens a new wallet, and the wallet is read', () async {
    final sent = await model.signUp(noor, noorsPassword);
    expect(state(), 'no wallet');
    expect(model.idle, isNull);

    await model.enterCode(sent, gateway.code);

    expect(state(), '₹0.00 noPapers');
    expect(model.wallet!.person.email, noor);
    expect(model.idle, const Duration(minutes: 30));
    expect(gateway.asksFor('GET', '/v1/wallet/movements'), hasLength(1));
  });

  test('Without an answer nobody is signed in, and it can be tried again', () async {
    final sent = await model.signIn(gateway.maya.email, gateway.maya.password);
    gateway.offline = true;
    await expectLater(model.enterCode(sent, gateway.code), throwsA(isA<NoAnswer>()));
    expect(state(), 'no wallet');

    gateway.offline = false;
    await expectLater(model.enterCode(sent, '000000'), throwsA(isA<Refused>()));
    expect(state(), 'no wallet');
    await model.enterCode(sent, gateway.code);
    expect(state(), '₹0.00');
  });

  test('Whoever has signed in sees their wallet at once, and their movements when those were read', () async {
    gateway.moveElsewhere(50000);
    final sent = await model.signIn(gateway.maya.email, gateway.maya.password);
    gateway.answersLeft = 1;
    await model.enterCode(sent, gateway.code);
    expect(state(), '₹500.00 movements unknown NoAnswer');

    gateway
      ..answersLeft = null
      ..offline = false;
    await model.refresh();
    expect(state(), '₹500.00 #1');
  });

  test('After a payment, the balance and the list are read again, and it is pointed out until something else is done', () async {
    await mayaHas(500);
    expect(state(), '₹500.00 #1', reason: 'nothing was done from here');

    await model.pay(tea());
    expect(state(), '₹480.00 #2 #1 new #2');
    expect(model.movements!.first.description, 'Asha’s Tea Stall');

    await model.refresh();
    expect(state(), '₹480.00 #2 #1 new #2');
    gateway.moveElsewhere(10000);
    await model.refresh();
    expect(state(), '₹580.00 #3 #2 #1 new #2', reason: 'the third was not done from here');
    await model.pay(tea());
    expect(state(), '₹560.00 #4 #3 #2 #1 new #4');
  });

  test('A refusal goes to who asked, and changes nothing', () async {
    await mayaHas(10);

    await expectLater(model.pay(tea()), throwsA(isA<Refused>()));

    expect(state(), '₹10.00 #1');
  });

  test('Asked again after its answer was lost, a payment is made once', () async {
    await mayaHas(500);
    final payment = tea();

    gateway.loseNextAnswer = true;
    await expectLater(model.pay(payment), throwsA(isA<NoAnswer>()));
    expect(state(), '₹500.00 #1 behind', reason: 'the app does not know yet');
    await model.pay(payment);

    expect(state(), '₹480.00 #2 #1 new #2');
    final sent = gateway.asksFor('POST', '/v1/sandbox/wallet/payments').map((request) => request.headers['Idempotency-Key']).toSet();
    expect(sent, {payment.key});
  });

  test('Every payment has a key of its own that nobody can guess', () {
    final keys = {for (var i = 0; i < 200; i++) tea().key};
    expect(keys, hasLength(200));
    expect(keys.every(RegExp(r'^[0-9a-f]{32}$').hasMatch), isTrue);
    final bytes = {for (final key in keys) ...RegExp('..').allMatches(key).map((byte) => byte[0])};
    expect(bytes.length, greaterThan(200), reason: 'any of the 256 there are is as likely as the others');
  });

  test('If the wallet cannot be read after money moved, the app says that what it shows may be old', () async {
    await mayaHas(500);

    gateway.answersLeft = 1;
    await model.pay(tea());
    expect(state(), '₹500.00 #1 behind NoAnswer');

    gateway
      ..answersLeft = null
      ..offline = false;
    await model.refresh();
    expect(state(), '₹480.00 #2 #1 new #2');
  });

  test('A payment is always in what is read after it, even while the wallet was being read', () async {
    await mayaHas(500);

    final reading = model.refresh();
    final paying = model.pay(tea());
    await Future.wait([reading, paying]);

    expect(state(), '₹480.00 #2 #1 new #2');
  });

  test('From when money is sent until the wallet was read after it, the wallet may lack it', () async {
    await mayaHas(500);
    final held = gateway.holdNextAnswer = Completer<void>();

    final paying = model.pay(tea());
    expect(state(), '₹500.00 #1 behind');
    final reading = model.refresh();
    await pumpEventQueue();
    expect(state(), '₹500.00 #1 busy behind', reason: 'what is asked for after it waits for it');
    held.complete();
    await Future.wait([paying, reading]);

    expect(state(), '₹480.00 #2 #1 new #2');
  });

  test('Reading the wallet does not settle what is still being sent', () async {
    await mayaHas(500);
    final slow = gateway.holdNextAnswer = Completer<void>();
    final readings = [model.refresh(), model.refresh()];
    await pumpEventQueue();
    final held = gateway.holdNextAnswer = Completer<void>();
    final paying = model.pay(tea());
    await pumpEventQueue();

    slow.complete();
    await Future.wait(readings);
    expect(state(), '₹480.00 #2 #1 behind', reason: 'the second reading began while the money was being sent');

    held.complete();
    await paying;
    expect(state(), '₹480.00 #2 #1 new #2', reason: 'it was read before, and it is new all the same');
  });

  test('What was read before the money was sent does not settle it', () async {
    await mayaHas(500);
    final slow = gateway.holdNextAnswer = Completer<void>();
    final reading = model.refresh();
    await pumpEventQueue();
    gateway.loseNextAnswer = true;
    await expectLater(model.pay(tea()), throwsA(isA<NoAnswer>()));

    slow.complete();
    await reading;
    expect(state(), '₹500.00 #1 behind', reason: 'the wallet was read before');

    await model.refresh();
    expect(state(), '₹480.00 #2 #1');
  });

  test('A refusal says nothing about an earlier try without an answer', () async {
    await mayaHas(500);
    final payment = tea();
    gateway.loseNextAnswer = true;
    await expectLater(model.pay(payment), throwsA(isA<NoAnswer>()));

    gateway.answerOnceWith = PretendGateway.refusal('TOO_MANY_REQUESTS', 429);
    await expectLater(model.pay(payment), throwsA(isA<Refused>()));

    expect(state(), '₹500.00 #1 behind');
    await model.refresh();
    expect(state(), '₹480.00 #2 #1');
  });

  test('What a card would pay is only asked for, so nothing has moved and nothing is said about it', () async {
    await gateway.letMayaIn();

    final offer = await model.offerTopUp(rupees(1000), 'USD');

    expect((offer.status, '${offer.charged}'), (TopUpStatus.offered, 'USD 12.21'));
    expect(state(), '₹0.00');
    await model.refresh();
    expect(state(), '₹0.00');
  });

  test('A card pays, and the money is in the wallet and pointed out', () async {
    await gateway.letMayaIn();

    final paid = await addWith(american);

    expect(paid.status, TopUpStatus.added);
    expect(state(), '₹1,000.00 #1 new #1');
    expect('${model.terms!.addedThisMonth}', '₹1,000.00');
  });

  test('While the bank waits for its code the wallet says so, and with the right one the money is in it', () async {
    await gateway.letMayaIn();

    final waiting = await addWith(german);
    expect(state(), '₹0.00 ₹1,000.00 awaitingCode');
    await model.enterBankCode(waiting, '111111');
    expect(state(), '₹0.00 ₹1,000.00 awaitingCode');
    expect(model.topUps.single.triesLeft, 2);
    await model.enterBankCode(waiting, PretendCards.bankCode);

    expect(state(), '₹1,000.00 #1 new #1');
  });

  test('What came to nothing is said until somebody has read it here', () async {
    await gateway.letMayaIn();
    final waiting = await addWith(poor);
    model.hasRead(waiting);
    expect(state(), '₹0.00 ₹1,000.00 awaitingCode', reason: 'something is still to be done about it');

    final ended = await model.enterBankCode(waiting, PretendCards.bankCode);
    expect(state(), '₹0.00 ₹1,000.00 notTaken');
    model.hasRead(ended);
    expect(state(), '₹0.00');
    await model.refresh();
    expect(state(), '₹0.00', reason: 'the gateway still tells it');
    await model.enterBankCode(await addWith(poor, rupees: 2000), PretendCards.bankCode);
    expect(state(), '₹0.00 ₹2,000.00 notTaken', reason: 'this is another one');
  });

  test('Money that is on its way can be looked for, until it is there', () async {
    gateway.cards.slow = true;
    await gateway.letMayaIn();
    final sent = await addWith(british);
    expect(state(), '₹0.00 ₹1,000.00 underWay');

    expect((await model.lookAgain(sent)).status, TopUpStatus.underWay);
    gateway.cards.arrive(gateway.maya);
    expect((await model.lookAgain(sent)).status, TopUpStatus.added);

    expect(state(), '₹1,000.00 #1 new #1');
  });

  test('A card whose answer was lost is sent again, and pays once', () async {
    await gateway.letMayaIn();
    final offer = await model.offerTopUp(rupees(1000), 'USD');

    gateway.loseNextAnswer = true;
    await expectLater(model.payByCard(offer, _card(american)), throwsA(isA<NoAnswer>()));
    expect(state(), '₹0.00 behind');
    expect((await model.payByCard(offer, _card(american))).status, TopUpStatus.added);

    expect(state(), '₹1,000.00 #1 new #1');
  });

  test('What is left goes back to the cards, and each part of it is pointed out', () async {
    await gateway.letMayaIn();
    await addWith(american);
    await addWith(british, rupees: 2000);

    final offer = await model.offerSendBack();
    expect(state(), '₹3,000.00 #2 #1 new #2', reason: 'nobody has agreed to it');
    final sent = await model.sendBack(offer);

    expect((sent.isDone, '${sent.total}'), (true, '₹3,000.00'));
    expect(state(), '₹0.00 #4 #3 #2 #1 new #4 #3');
  });

  test('What a card has not got back yet is said', () async {
    await gateway.letMayaIn();
    await addWith(american);
    gateway.cards.slow = true;

    final sent = await model.sendBack(await model.offerSendBack());

    expect(sent.isDone, isFalse);
    expect(state(), '₹0.00 #2 #1 new #2 USD 11.68 on its way back');
    gateway.cards.arrive(gateway.maya);
    await model.refresh();
    expect(state(), '₹0.00 #2 #1 new #2');
  });

  test('Earlier movements come below the later ones, until there are no more', () async {
    gateway = PretendGateway(pageSize: 2);
    model = gateway.model;
    await gateway.letMayaIn();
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
    await gateway.letMayaIn();
    final slow = gateway.holdNextAnswer = Completer<void>();
    final readings = [model.refresh(), model.refresh()];
    await pumpEventQueue();
    expect(gateway.asksFor('GET', '/v1/wallet'), hasLength(1));

    slow.complete();
    await Future.wait(readings);
    expect(gateway.asksFor('GET', '/v1/wallet'), hasLength(2));
  });

  test('A fault of the app in one request does not stop the next', () async {
    await gateway.letMayaIn();
    gateway.moveElsewhere(50000);
    gateway.faultOnce = StateError('This is a fault');
    await expectLater(model.refresh(), throwsStateError);

    await model.refresh();
    expect(state(), '₹500.00 #1');
  });

  test('Whoever the gateway no longer lets in is signed out here too, and nothing of their wallet stays', () async {
    gateway = PretendGateway(pageSize: 1);
    model = gateway.model;
    await mayaHas(500);
    await model.pay(tea());
    expect(state(), '₹480.00 #2 and earlier new #2');
    gateway.signEverybodyOut();

    await model.refresh();

    expect(state(), 'no wallet signed out: over');
    expect(model.idle, isNull);
    await gateway.letMayaIn();
    expect(state(), '₹480.00 #2 and earlier');
  });

  test('That they are signed out also shows, at once, when they ask for something', () async {
    for (final ask in [() => model.pay(tea()), () => model.offerTopUp(rupees(1000), 'USD'), model.offerSendBack]) {
      await gateway.letMayaIn();
      gateway.signEverybodyOut();
      final heard = <String>[];
      void hear() => heard.add(state());
      model.addListener(hear);

      await expectLater(ask(), throwsA(isA<SessionOver>()));

      model.removeListener(hear);
      expect(heard.last, 'no wallet signed out: over', reason: 'whatever is on the screen has to hear of it');
      expect(state(), 'no wallet signed out: over');
    }
  });

  test('Whoever signed out here is not told that they were signed out', () async {
    await gateway.letMayaIn();
    gateway.signEverybodyOut();
    final held = gateway.holdNextAnswer = Completer<void>();
    final paying = model.pay(tea());
    await pumpEventQueue();
    await model.signOut();

    held.complete();
    await expectLater(paying, throwsA(isA<SessionOver>()));
    expect(state(), 'no wallet');
  });

  test('Whoever signs out while something is worked out for them hears no more of it', () async {
    await gateway.letMayaIn();
    final held = gateway.holdNextAnswer = Completer<void>();
    final asking = model.offerTopUp(rupees(1000), 'USD');
    await pumpEventQueue();
    await model.signOut();

    held.complete();
    await expectLater(asking, throwsA(isA<SessionOver>()));
    expect(state(), 'no wallet');
  });

  test('Signing out tells the gateway and forgets the wallet, whether or not the gateway answers', () async {
    await gateway.letMayaIn();
    await model.signOut();
    expect(state(), 'no wallet');
    expect(gateway.asksFor('DELETE', '/v1/wallet/session'), hasLength(1));

    await gateway.letMayaIn();
    gateway.offline = true;
    await model.refresh();
    expect(state(), '₹0.00 NoAnswer');
    await model.signOut();
    expect(state(), 'no wallet');

    final asked = gateway.asked.length;
    await model.signOut();
    await model.refresh();
    await model.showEarlier();
    await model.sendPapers(passport: 'TEST00001', visa: 'VISA00030');
    await model.freeze();
    await model.unfreeze();
    for (final ask in [() => model.pay(tea()), () => model.offerTopUp(rupees(1000), 'USD'), model.offerSendBack]) {
      await expectLater(ask(), throwsA(isA<SessionOver>()));
    }
    expect(gateway.asked, hasLength(asked), reason: 'there is nothing to ask about');
    expect(state(), 'no wallet');
  });

  test('Whoever signs out is out at once, however long the gateway takes', () async {
    await gateway.letMayaIn();
    final heard = <String>[];
    model.addListener(() => heard.add(state()));

    final held = gateway.holdNextAnswer = Completer<void>();
    final leaving = model.signOut();
    await pumpEventQueue();
    expect(heard, ['no wallet']);

    held.complete();
    await leaving;
  });

  test('Whoever signs in sees nothing of whoever was signed in before', () async {
    await gateway.letMayaIn();
    await addWith(american);
    await addWith(german);
    expect(state(), '₹1,000.00 #1 ₹1,000.00 awaitingCode');

    final next = await model.signUp(noor, noorsPassword);
    gateway.answersLeft = 1; // the code is taken, and then nobody answers any more
    await model.enterCode(next, gateway.code);

    expect(state(), '₹0.00 noPapers movements unknown NoAnswer');
  });

  test('An answer that comes after signing out is not shown', () async {
    await gateway.letMayaIn();
    gateway.moveElsewhere(50000);

    final reading = model.refresh();
    await model.signOut();
    await reading;

    expect(state(), 'no wallet');
  });

  test('Money that was still being sent at signing out does not trouble whoever signs in next', () async {
    await mayaHas(500);
    final held = gateway.holdNextAnswer = Completer<void>();
    final paying = model.pay(tea());
    await pumpEventQueue();
    await model.signOut();
    expect(state(), 'no wallet');

    final next = await model.signUp(noor, noorsPassword);
    final entering = model.enterCode(next, gateway.code);
    held.complete();
    await Future.wait([expectLater(paying, throwsA(isA<SessionOver>())), entering]);

    expect(state(), '₹0.00 noPapers');
  });

  test('Papers are sent, and the wallet then says that staff look at them', () async {
    await model.enterCode(await model.signUp(noor, noorsPassword), gateway.code);

    await model.sendPapers(passport: 'TEST00001', visa: 'VISA00030');

    expect(state(), '₹0.00 underReview');
    expect((model.wallet!.person.passport, model.wallet!.person.visa), ('0001', '0030'));
  });

  test('Papers that are refused go to who sent them, and change nothing', () async {
    await model.enterCode(await model.signUp(noor, noorsPassword), gateway.code);

    await expectLater(
      model.sendPapers(passport: 'TEST00005', visa: 'VISA00030'),
      throwsA(isA<Refused>().having((refused) => refused.code, 'code', 'UNDER_AGE')),
    );

    expect(state(), '₹0.00 noPapers');
  });

  test('If the answer to papers is lost, the wallet says whether they arrived', () async {
    await model.enterCode(await model.signUp(noor, noorsPassword), gateway.code);

    gateway.loseNextAnswer = true;
    await expectLater(model.sendPapers(passport: 'TEST00001', visa: 'VISA00030'), throwsA(isA<NoAnswer>()));

    expect(state(), '₹0.00 underReview');
  });

  test('Freezing signs out here too, and says why', () async {
    await gateway.letMayaIn();

    await model.freeze();

    expect(state(), 'no wallet signed out: frozen');
    expect(gateway.maya.frozenByYouAt, isNotNull);
    await gateway.letMayaIn();
    expect(state(), '₹0.00 frozen');
    await model.unfreeze();
    expect(state(), '₹0.00');
    expect(gateway.maya.frozenByYouAt, isNull);
  });

  test('A freeze that did not arrive goes to who asked, and nobody is signed out', () async {
    await gateway.letMayaIn();
    gateway.offline = true;

    await expectLater(model.freeze(), throwsA(isA<NoAnswer>()));

    expect(state(), '₹0.00 NoAnswer');
  });

  test('A freeze whose answer was lost has signed out here too', () async {
    await gateway.letMayaIn();
    gateway.loseNextAnswer = true;

    await expectLater(model.freeze(), throwsA(isA<NoAnswer>()));

    expect(gateway.maya.frozenByYouAt, isNotNull);
    expect(state(), 'no wallet signed out: over');
  });

  test('A freeze that is done after somebody else signed in leaves their wallet open', () async {
    await gateway.letMayaIn();
    final held = gateway.holdNextAnswer = Completer<void>();
    final freezing = model.freeze();
    await pumpEventQueue();
    await model.signOut();
    await model.enterCode(await model.signUp(noor, noorsPassword), gateway.code);

    held.complete();
    await freezing;

    expect(state(), '₹0.00 noPapers');
  });

  test('If unfreezing fails, the wallet says what is so, and why it failed', () async {
    gateway.maya.frozenByYouAt = gateway.now;
    await gateway.letMayaIn();

    gateway.answerOnceWith = PretendGateway.refusal('WALLET_BUSY', 503);
    await model.unfreeze();
    expect(state(), '₹0.00 frozen Refused');

    gateway.loseNextAnswer = true;
    await model.unfreeze();
    expect(state(), '₹0.00 NoAnswer', reason: 'it was done, and the wallet was read after it');
  });

  test('A wallet can be frozen by somebody who is not signed in', () async {
    await expectLater(model.freezeWithoutSigningIn(gateway.maya.email, 'not that one'), throwsA(isA<Refused>()));
    expect(state(), 'no wallet');

    await model.freezeWithoutSigningIn(gateway.maya.email, gateway.maya.password);

    expect(state(), 'no wallet signed out: frozen');
    expect(gateway.maya.frozenByYouAt, isNotNull);
    await gateway.letMayaIn();
    expect(state(), '₹0.00 frozen', reason: 'whoever signs in is not told that they were signed out');
  });

  test('Whoever is signed out because nobody was here is told so', () async {
    await gateway.letMayaIn();

    await model.signOut(away: true);

    expect(state(), 'no wallet signed out: over');
    expect(gateway.asksFor('DELETE', '/v1/wallet/session'), hasLength(1), reason: 'the gateway is told all the same');
    await gateway.letMayaIn();
    await model.signOut();
    expect(state(), 'no wallet');
  });

  test('Whoever listens hears of every change, and nothing after the model is done with', () async {
    final heard = <String>[];
    Future<void> hears(Future<void> Function() work, List<String> states) async {
      heard.clear();
      await work();
      expect(heard, states);
    }

    model.addListener(() => heard.add(state()));
    gateway.moveElsewhere(3000);
    final sent = await model.signIn(gateway.maya.email, gateway.maya.password);
    await hears(() => model.enterCode(sent, gateway.code), ['₹30.00 movements unknown busy', '₹30.00 #1']);
    await hears(() => model.pay(tea()), ['₹30.00 #1 behind', '₹30.00 #1 busy behind', '₹10.00 #2 #1 new #2']);
    await hears(() => expectLater(model.pay(tea()), throwsA(isA<Refused>())), ['₹10.00 #2 #1 new #2 behind', '₹10.00 #2 #1 new #2']);
    await hears(() => model.offerTopUp(rupees(1000), 'USD'), []);
    final waiting = await addWith(poor);
    await hears(() async => model.hasRead(waiting), []);
    final ended = await model.enterBankCode(waiting, PretendCards.bankCode);
    await hears(() async => model.hasRead(ended), ['₹10.00 #2 #1']);
    gateway.signEverybodyOut();
    await hears(() => expectLater(model.pay(tea()), throwsA(isA<SessionOver>())), ['₹10.00 #2 #1 behind', 'no wallet signed out: over']);

    await hears(model.signOut, []);
    await hears(gateway.letMayaIn, ['₹10.00 movements unknown busy', '₹10.00 #2 #1']);
    await hears(() => expectLater(model.sendPapers(passport: 'TEST00001', visa: 'VISA00030'), throwsA(isA<Refused>())), [
      '₹10.00 #2 #1 busy',
      '₹10.00 #2 #1',
    ]);
    await hears(model.unfreeze, ['₹10.00 #2 #1 busy', '₹10.00 #2 #1']);
    await hears(model.freeze, ['no wallet signed out: frozen']);
    await hears(gateway.letMayaIn, ['₹10.00 frozen movements unknown busy', '₹10.00 frozen #2 #1']);
    await hears(model.signOut, ['no wallet']);

    final freezing = model.freezeWithoutSigningIn(gateway.maya.email, gateway.maya.password);
    model.dispose();
    await freezing;
  });
}

CardDetails _card(String number) => CardDetails(number: number, month: 12, year: 2029, securityCode: '123');
