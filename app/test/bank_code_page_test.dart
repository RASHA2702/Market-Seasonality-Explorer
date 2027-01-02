import 'dart:async';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';

import 'on_screen.dart';
import 'pretend_cards.dart';
import 'pretend_gateway.dart';

/// Typing the code that the bank of a card wants, and what comes of it.
void main() {
  setUp(() => gateway = PretendGateway());

  /// Maya adds ₹5,000 with a card whose bank wants a code. It pays in dollars if nothing else is said.
  Future<void> goThere(
    WidgetTester tester, {
    String card = german,
    Size size = phone,
    (String, String) pays = ('US dollars', 'USD 61.01'),
  }) async {
    final (currency, price) = pays;
    await show(tester, size: size);
    await open(tester);
    await askWhatItCosts(tester, '5000', currency: currency);
    await enterCard(tester, card);
    await tap(tester, 'Pay $price');
    gateway.asked.clear();
  }

  Iterable<Object?> codesAsked() =>
      gateway.asked.where((request) => request.url.path.endsWith('/code')).map((request) => jsonOf(request)['code']);

  testWidgets('With the code from the bank the card pays', (tester) async {
    await goThere(tester);
    expect(find.text('Your bank wants a code'), findsOneWidget);
    expect(find.text('After that, your Visa ending in 3184 can pay USD 61.01 for ₹5,000.00. The bank waits until 21:20.'), findsOneWidget);
    expect(find.text('No bank sends anything in this trial. The code is 123456.'), findsOneWidget);

    await enter(tester, ' ${PretendCards.bankCode} '); // as it may come out of a message

    expect(codesAsked(), [PretendCards.bankCode]);
    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
    expect(find.text('+₹5,000.00'), findsOneWidget);
  });

  testWidgets('A phone can offer the code from the message of the bank', (tester) async {
    await goThere(tester);

    expect(tester.testTextInput.isVisible, isTrue);
    final asks = tester.testTextInput.setClientArgs!;
    expect(asks['inputType'], containsPair('name', 'TextInputType.number'));
    expect((asks['autofill'] as Map<String, dynamic>)['hints'], [AutofillHints.oneTimeCode]);
    await tester.enterText(find.byType(TextField), '1' * 30);
    expect(typed(tester, 'Code from your bank'), '1' * 20);
  });

  testWidgets('Nothing takes the cursor out of the field, and the code is forgotten before another page has a cursor', (tester) async {
    const opens = 'TextInput.setClient';
    const ends = 'TextInput.finishAutofillContext'; // with this a browser ends all typing, on whichever page
    List<MethodCall> told() => [
      for (final call in tester.testTextInput.log)
        if (call.method == opens || call.method == ends) call,
    ];

    await goThere(tester, size: computer);
    expect(told().last.method, opens); // though the page of the card is gone by now
    expect(tester.testTextInput.isVisible, isTrue);

    tester.testTextInput.log.clear();
    await tap(tester, 'Use another card');
    expect(told().map((call) => call.method), [ends, opens]);
    expect(told().first.arguments, isFalse); // nothing to keep

    await enterCard(tester, german);
    await tap(tester, 'Pay USD 61.01');
    tester.testTextInput.log.clear();
    await tap(tester, 'Back to my wallet');
    expect(told().map((call) => (call.method, call.arguments)), [(ends, false)]);
  });

  testWidgets('A wrong code is said beside it, with how often it can still be tried', (tester) async {
    await goThere(tester);
    await enter(tester, ' ');
    expect(find.text('Enter the code.'), findsOneWidget);
    expect(codesAsked(), isEmpty);

    await enter(tester, '111111');
    expect(find.text('That was not the code. You can try 2 times more.'), findsOneWidget);
    expect(typed(tester, 'Code from your bank'), isEmpty);
    await type(tester, 'Code from your bank', '2');
    expect(find.textContaining('That was not the code.'), findsNothing);
    await enter(tester, '222222');
    expect(find.text('That was not the code. You can try once more.'), findsOneWidget);
    await enter(tester, '333333');

    expect(find.text('₹5,000.00 was not added'), findsOneWidget);
    expect(find.text('The code from your bank was wrong too often. Nothing was taken from your card.'), findsOneWidget);
    expect(find.byType(TextField), findsNothing);
  });

  testWidgets('While the bank is asked nothing can be changed, and two quick presses ask once', (tester) async {
    await goThere(tester);
    await type(tester, 'Code from your bank', '111111');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tester.tap(find.text('Confirm'));
    await tester.tap(find.text('Confirm')); // before the button can show that it was pressed
    await tester.pumpAndSettle();

    expect([usable(tester, 'Asking your bank…'), usable(tester, 'Use another card')], [false, false]);
    expect(tester.widget<TextField>(find.byType(TextField)).enabled, isFalse);
    held.complete();
    await tester.pumpAndSettle();
    expect(codesAsked(), hasLength(1));
    expect(find.text('That was not the code. You can try 2 times more.'), findsOneWidget);
  });

  testWidgets('If the answer is lost, the code can be sent again, and the card pays once', (tester) async {
    final handle = tester.ensureSemantics();
    await goThere(tester);
    gateway.loseNextAnswer = true;
    await enter(tester, PretendCards.bankCode);

    expect(readOut(), ['No answer came, so it is not clear yet whether your card was charged. Try again: it cannot be charged twice.']);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Confirm');
    expect(readOut(), isEmpty, reason: 'that was about the try before');
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
    expect(gateway.maya.balance.toGateway(), '5000.00');
    handle.dispose();
  });

  testWidgets('What the gateway says instead of an answer is said, and the code is kept', (tester) async {
    await goThere(tester);
    gateway.answerOnceWith = PretendGateway.refusal('TOO_MANY_REQUESTS', 429);
    await enter(tester, PretendCards.bankCode);

    expect(find.text('That was a lot in a short time. Wait a minute, then try again.'), findsOneWidget);
    expect(typed(tester, 'Code from your bank'), PretendCards.bankCode);
    await tap(tester, 'Confirm');
    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
  });

  testWidgets('If the bank says no, that is said, and another card can pay the same', (tester) async {
    await goThere(tester, card: poor);
    await enter(tester, PretendCards.bankCode);

    expect(find.text('₹5,000.00 was not added'), findsOneWidget);
    expect(find.text('There is not enough money on this card. Nothing was taken from your card.'), findsOneWidget);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tester.tap(find.text('Try another card'));
    await tester.tap(find.text('Try another card')); // before the button can show that it was pressed
    await tester.pumpAndSettle();
    held.complete();
    await tester.pumpAndSettle();
    expect(gateway.asksFor('POST', '/v1/wallet/top-ups'), hasLength(1));
    expect(find.text('USD 61.01'), findsOneWidget);
    expect(find.text('Back to my wallet'), findsOneWidget, reason: 'the page where the amount was entered is gone');
    await enterCard(tester, american);
    await tap(tester, 'Pay USD 61.01');
    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
    expect(find.textContaining('was not added'), findsNothing);
  });

  testWidgets('Whoever does not get a code can use another card, and the first one never pays', (tester) async {
    await goThere(tester);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tester.tap(find.text('Use another card'));
    await tester.tap(find.text('Use another card')); // before the button can show that it was pressed
    await tester.pumpAndSettle();
    expect([usable(tester, 'One moment…'), usable(tester, 'Confirm')], [false, false]);
    held.complete();
    await tester.pumpAndSettle();
    expect(gateway.asksFor('POST', '/v1/wallet/top-ups'), hasLength(1));
    await enterCard(tester, american);
    await tap(tester, 'Pay USD 61.01');

    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
    expect(find.text('Your bank wants a code'), findsNothing);
    expect(gateway.maya.balance.toGateway(), '5000.00');
    expect([for (final topUp in gateway.maya.topUps) topUp.status], ['NotTaken', 'Added']);
  });

  testWidgets('As long as nobody knows whether this card has paid, no other one is asked', (tester) async {
    await goThere(tester);
    gateway.loseNextAnswer = true;
    await enter(tester, PretendCards.bankCode);
    gateway.offline = true;
    await tap(tester, 'Use another card');
    expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);
    expect(find.text('Your bank wants a code'), findsOneWidget);
    gateway.offline = false;
    await tap(tester, 'Use another card');

    expect(find.text('Added ₹5,000.00.'), findsOneWidget, reason: 'it had paid');
    expect(gateway.asksFor('POST', '/v1/wallet/top-ups'), isEmpty);
    expect(gateway.maya.balance.toGateway(), '5000.00');
  });

  testWidgets('If the code never got there, another card can be used', (tester) async {
    await goThere(tester);
    gateway.offline = true;
    await enter(tester, PretendCards.bankCode);
    gateway.offline = false;
    await tap(tester, 'Use another card');

    expect(find.text('Your card pays'), findsOneWidget);
    expect(find.text('USD 61.01'), findsOneWidget);
  });

  testWidgets('If another card cannot be used, that is said here', (tester) async {
    await goThere(tester);
    gateway.answerOnceWith = PretendGateway.refusal('PRICE_STALE', 503);
    await tap(tester, 'Use another card');

    const said = 'There is no exchange rate just now. Try again in a few minutes.';
    expect(find.text(said), findsOneWidget);
    expect([usable(tester, 'Use another card'), usable(tester, 'Confirm')], [true, true]);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Use another card');
    expect(find.text(said), findsNothing, reason: 'that was about the try before');
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('Your card pays'), findsOneWidget);
  });

  testWidgets('Another card pays the same amount in the same currency', (tester) async {
    await goThere(tester, pays: ('British pounds', 'GBP 48.04'));
    await tap(tester, 'Use another card');

    expect(jsonOf(gateway.asksFor('POST', '/v1/wallet/top-ups').single), {'amount': '5000.00', 'currency': 'GBP'});
    expect(find.text('GBP 48.04'), findsOneWidget);
  });

  testWidgets('If the wallet was frozen meanwhile, no other card is asked, and the wallet says why', (tester) async {
    await goThere(tester);
    gateway.maya.frozenByUsAt = DateTime(2026, 12, 28, 21);
    await tap(tester, 'Use another card');

    expect(find.byType(TextField), findsNothing);
    expect(find.textContaining('We froze this wallet today.'), findsOneWidget);
  });

  testWidgets('If the wallet was frozen before the code came, the money goes back, and no other card is offered', (tester) async {
    await goThere(tester);
    gateway.maya.frozenByUsAt = DateTime(2026, 12, 28, 21);
    await enter(tester, PretendCards.bankCode);

    expect(find.text('₹5,000.00 was not added'), findsOneWidget);
    expect(find.textContaining('All of the money went back to your card.'), findsOneWidget);
    expect(find.text('Try another card'), findsNothing);
    await tap(tester, 'Back to my wallet');
    expect(find.textContaining('We froze this wallet today.'), findsOneWidget);
  });

  testWidgets('Whoever comes later finds the way to the code in their wallet, unless the bank has stopped waiting', (tester) async {
    await goThere(tester);
    await tap(tester, 'Back to my wallet');
    expect(gateway.asked, isEmpty, reason: 'no code was sent, so there is nothing to find out');
    expect(find.text('Your bank wants a code'), findsOneWidget);
    expect(find.textContaining('The bank waits until 21:20.'), findsOneWidget);
    await tap(tester, 'Enter the code');
    expect(find.text('Code from your bank'), findsOneWidget);
    gateway.now = gateway.now.add(const Duration(minutes: 6));
    await enter(tester, PretendCards.bankCode);

    expect(find.text('₹5,000.00 was not added'), findsOneWidget);
    expect(find.textContaining('Your bank did not agree in time.'), findsOneWidget);
    await tap(tester, 'Back to my wallet');
    expect(find.text('Nothing in it yet'), findsOneWidget);
    expect(find.textContaining('was not added'), findsNothing, reason: 'they have read it');
  });

  testWidgets('Whoever leaves without an answer sees what became of it', (tester) async {
    await goThere(tester);
    gateway.loseNextAnswer = true;
    await enter(tester, PretendCards.bankCode);
    await tap(tester, 'Back to my wallet');

    expect(find.text('₹5,000.00'), findsOneWidget);
    expect(find.text('Your bank wants a code'), findsNothing);
    expect(usable(tester, 'Pay a test shop'), isTrue);
  });

  for (final press in ['Confirm', 'Use another card']) {
    testWidgets('Whoever was signed out is told so after pressing $press', (tester) async {
      await goThere(tester);
      await type(tester, 'Code from your bank', PretendCards.bankCode);
      gateway.signEverybodyOut();
      await tap(tester, press);

      expect(find.byType(TextField), findsNothing);
      expect(find.text('You were signed out'), findsOneWidget);
    });
  }
}
