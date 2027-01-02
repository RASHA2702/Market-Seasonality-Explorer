import 'dart:async';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';

import 'on_screen.dart';
import 'pretend_cards.dart';
import 'pretend_gateway.dart';

/// Sending what is left back to the cards it came from.
void main() {
  setUp(() => gateway = PretendGateway());

  Future<void> pay(WidgetTester tester, String card, {String amount = '5000', String currency = 'US dollars'}) async {
    await askWhatItCosts(tester, amount, currency: currency);
    await enterCard(tester, card);
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pumpAndSettle();
    await tester.pumpAndSettle(const Duration(seconds: 5)); // the message at the foot is gone
  }

  /// Maya has added ₹5,000 with a British card, and wants it back.
  Future<void> goThere(WidgetTester tester) async {
    await show(tester);
    await open(tester);
    await pay(tester, british);
    gateway.asked.clear();
    await tap(tester, 'Send back what is left');
  }

  Iterable<String> confirmed() => gateway.asked.map((request) => request.url.path).where((path) => path.endsWith('/confirm'));

  testWidgets('What the card gets is shown first, and then sent', (tester) async {
    await goThere(tester);

    expect(
      find.text('It goes to the cards it came from, at today’s rate. Sending it is free. The fee for adding it is not paid back.'),
      findsOneWidget,
    );
    expect([find.text('Visa ending in 0000 gets').evaluate().length, find.text('USD 58.41').evaluate().length], [1, 1]);
    expect(find.text('for ₹5,000.00, at USD 1 = ₹85.5933'), findsOneWidget);
    expect(find.text('This holds until 21:25.'), findsOneWidget);
    expect(find.textContaining('stays in your wallet'), findsNothing);
    expect(gateway.maya.balance.toGateway(), '5000.00');
    await tap(tester, 'Send ₹5,000.00 back');

    expect(find.text('Sent ₹5,000.00 back.'), findsOneWidget);
    expect(find.text('₹0.00'), findsOneWidget);
    expect(find.text('Back to Visa ending in 0000'), findsOneWidget);
    expect(find.text('Send back what is left'), findsNothing, reason: 'nothing is');
  });

  testWidgets('Each card gets its own currency, the last one first, and what no card paid stays', (tester) async {
    gateway.moveElsewhere(30000, description: 'Test money');
    await show(tester);
    await open(tester);
    await pay(tester, american, amount: '1000');
    await pay(tester, british, amount: '2000', currency: 'Euros');
    await tap(tester, 'Pay a test shop');
    await tap(tester, 'Pay ₹20.00');
    await tap(tester, 'Send back what is left');

    expect(tester.getTopLeft(find.text('EUR 21.63')).dy, lessThan(tester.getTopLeft(find.text('USD 11.68')).dy));
    expect(find.text('₹280.00 stays in your wallet, because no card gets back more than it paid.'), findsOneWidget);
    await tap(tester, 'Send ₹3,000.00 back');
    expect(find.text('₹280.00'), findsOneWidget);
  });

  testWidgets('With money that no card has paid there is nothing to send, and it says so', (tester) async {
    gateway.moveElsewhere(30000, description: 'Test money');
    await show(tester);
    await open(tester);
    await tap(tester, 'Send back what is left');

    expect(find.text('What is in your wallet did not come from a card, so it cannot go back to one.'), findsOneWidget);
    expect([find.text('Try again').evaluate(), find.textContaining('This holds until').evaluate()], [isEmpty, isEmpty]);
    await tap(tester, 'Back');
    expect(find.text('₹300.00'), findsOneWidget);
  });

  testWidgets('Until it is known what the cards get, that is said and nothing can be sent', (tester) async {
    await show(tester);
    await open(tester);
    await pay(tester, british);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Send back what is left');

    expect(find.text('Working out what your cards get…'), findsOneWidget);
    expect(find.textContaining('Send ₹'), findsNothing);
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('Working out what your cards get…'), findsNothing);
    expect(usable(tester, 'Send ₹5,000.00 back'), isTrue);
  });

  for (final (what, fail, said) in <(String, void Function(), String)>[
    ('no answer comes', () => gateway.offline = true, 'No answer came. Check your connection, then try again.'),
    (
      'there is no rate',
      () => gateway.answerOnceWith = PretendGateway.refusal('PRICE_STALE', 503),
      'There is no exchange rate just now. Try again in a few minutes.',
    ),
  ]) {
    testWidgets('If $what, that is said and it can be tried again', (tester) async {
      final handle = tester.ensureSemantics();
      await show(tester);
      await open(tester);
      await pay(tester, british);
      fail();
      await tap(tester, 'Send back what is left');

      expect(readOut(), [said]);
      gateway
        ..offline = false
        ..asked.clear();
      final held = gateway.holdNextAnswer = Completer<void>();
      await tester.tap(find.text('Try again'));
      await tester.tap(find.text('Try again')); // before the button can show that it was pressed
      await tester.pumpAndSettle();
      expect(find.text(said), findsNothing);
      expect(find.text('Working out what your cards get…'), findsOneWidget);
      held.complete();
      await tester.pumpAndSettle();
      expect(find.text('USD 58.41'), findsOneWidget);
      expect(gateway.asked, hasLength(1));
      handle.dispose();
    });
  }

  testWidgets('Two quick presses send it once', (tester) async {
    await goThere(tester);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tester.ensureVisible(find.text('Send ₹5,000.00 back'));
    await tester.tap(find.text('Send ₹5,000.00 back'));
    await tester.tap(find.text('Send ₹5,000.00 back')); // before the button can show that it was pressed
    await tester.pumpAndSettle();

    expect(usable(tester, 'Sending…'), isFalse);
    held.complete();
    await tester.pumpAndSettle();
    expect(confirmed(), hasLength(1));
    expect(gateway.maya.movements, hasLength(2));
  });

  testWidgets('If the answer is lost, it can be sent again, and goes back once', (tester) async {
    final handle = tester.ensureSemantics();
    await goThere(tester);
    gateway.loseNextAnswer = true;
    await tap(tester, 'Send ₹5,000.00 back');

    expect(readOut(), ['No answer came, so it is not clear yet whether this was sent. Try again: it cannot be sent twice.']);
    await tap(tester, 'Try again');
    expect(find.text('Sent ₹5,000.00 back.'), findsOneWidget);
    expect(gateway.maya.movements, hasLength(2));
    handle.dispose();
  });

  testWidgets('A second try that is refused for now leaves the first one open', (tester) async {
    await goThere(tester);
    gateway.loseNextAnswer = true;
    await tap(tester, 'Send ₹5,000.00 back');
    gateway.answerOnceWith = PretendGateway.refusal('WALLET_BUSY', 503);
    await tap(tester, 'Try again');

    expect(find.text('The wallet is busy. Try again in a moment.'), findsOneWidget);
    expect(find.textContaining('it cannot be sent twice'), findsOneWidget);
    await tap(tester, 'Try again');
    expect(find.text('Sent ₹5,000.00 back.'), findsOneWidget);
  });

  testWidgets('A first try that is refused for now is only that', (tester) async {
    await goThere(tester);
    gateway.answerOnceWith = PretendGateway.refusal('WALLET_BUSY', 503);
    await tap(tester, 'Send ₹5,000.00 back');

    expect(find.text('The wallet is busy. Try again in a moment.'), findsOneWidget);
    expect(find.textContaining('it cannot be sent twice'), findsNothing);
    expect(usable(tester, 'Send ₹5,000.00 back'), isTrue);
  });

  testWidgets('A rate that no longer holds is asked for again, and nobody gets less than they have seen', (tester) async {
    final handle = tester.ensureSemantics();
    await goThere(tester);
    gateway
      ..now = gateway.now.add(const Duration(minutes: 11))
      ..cards.rates['USD'] = (inward: 850000, back: 867000);
    await tap(tester, 'Send ₹5,000.00 back');

    expect(readOut(), ['That could not be sent any more. This is what your cards get now.']);
    expect(find.text('USD 57.67'), findsOneWidget);
    expect(find.text('This holds until 21:36.'), findsOneWidget);
    expect(gateway.maya.balance.toGateway(), '5000.00');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Send ₹5,000.00 back');
    expect(readOut(), isEmpty, reason: 'they have agreed to what it is now');
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('Sent ₹5,000.00 back.'), findsOneWidget);
    handle.dispose();
  });

  testWidgets('If the first try did not arrive and the rate no longer holds then, it is clear that nothing was sent', (tester) async {
    await goThere(tester);
    gateway.offline = true;
    await tap(tester, 'Send ₹5,000.00 back');
    expect(find.textContaining('it cannot be sent twice'), findsOneWidget);
    gateway
      ..offline = false
      ..now = gateway.now.add(const Duration(minutes: 11));
    await tap(tester, 'Try again');

    expect(find.text('That could not be sent any more. This is what your cards get now.'), findsOneWidget);
    expect(find.textContaining('it cannot be sent twice'), findsNothing);
    expect(usable(tester, 'Send ₹5,000.00 back'), isTrue);
  });

  testWidgets('Whoever uses the keyboard is at no button for an offer they have not seen', (tester) async {
    await show(tester, size: computer);
    await open(tester);
    await pay(tester, british);
    gateway.offline = true;
    await tap(tester, 'Send back what is left');
    gateway.offline = false;
    await tabTo(tester, 'Try again');
    await press(tester, LogicalKeyboardKey.enter);
    expect([find.text('Send ₹5,000.00 back').evaluate().length, atTheKeyboard(tester)], [1, null]);

    gateway
      ..now = gateway.now.add(const Duration(minutes: 11))
      ..cards.rates['USD'] = (inward: 850000, back: 867000);
    await tabTo(tester, 'Send ₹5,000.00 back');
    await press(tester, LogicalKeyboardKey.enter);
    expect([find.text('USD 57.67').evaluate().length, atTheKeyboard(tester)], [1, null]);
    await press(tester, LogicalKeyboardKey.enter);
    expect(gateway.maya.balance.toGateway(), '5000.00');
  });

  testWidgets('If somebody paid with the wallet elsewhere meanwhile, what is left by now is shown', (tester) async {
    await goThere(tester);
    gateway.moveElsewhere(-100000, description: 'Meera’s Thali House', kind: 'Payment');
    await tap(tester, 'Send ₹5,000.00 back');

    expect(find.text('That could not be sent any more. This is what your cards get now.'), findsOneWidget);
    await tap(tester, 'Back');
    expect([find.text('₹4,000.00').evaluate().length, find.text('Meera’s Thali House').evaluate().length], [1, 1]);
    await tap(tester, 'Send back what is left');
    await tap(tester, 'Send ₹4,000.00 back');
    expect(find.text('Sent ₹4,000.00 back.'), findsOneWidget);
  });

  testWidgets('If nothing can be sent any more, that is said, and what it would have been is gone', (tester) async {
    await goThere(tester);
    gateway.maya.frozenByUsAt = DateTime(2026, 12, 28, 21);
    await tap(tester, 'Send ₹5,000.00 back');

    expect(find.text('This wallet is frozen, so nothing can go in or out.'), findsOneWidget);
    expect([find.text('USD 58.41').evaluate(), find.textContaining('This is what your cards get now').evaluate()], [isEmpty, isEmpty]);
    expect(find.text('Try again'), findsNothing);
    await tap(tester, 'Back');
    expect(find.textContaining('We froze this wallet today.'), findsOneWidget);
  });

  testWidgets('If the wallet was frozen before, the page at the start knows it afterwards', (tester) async {
    await show(tester);
    await open(tester);
    await pay(tester, british);
    gateway.maya.frozenByUsAt = DateTime(2026, 12, 28, 21);
    await tap(tester, 'Send back what is left');

    expect(find.text('This wallet is frozen, so nothing can go in or out.'), findsOneWidget);
    await tap(tester, 'Back');
    expect(find.textContaining('We froze this wallet today.'), findsOneWidget);
    expect(find.text('Pay a test shop'), findsNothing);
  });

  testWidgets('After the visa has ended it goes back as well', (tester) async {
    await show(tester);
    await open(tester);
    await pay(tester, british);
    gateway.maya.status = 'VisaOver';
    await comeBack(tester);
    await tap(tester, 'Send back what is left');
    await tap(tester, 'Send ₹5,000.00 back');

    expect(find.text('Sent ₹5,000.00 back.'), findsOneWidget);
    expect(find.text('Your visa has ended. Enter your new one to go on.'), findsOneWidget);
  });

  for (final (status, next) in [('Approved', 'Freeze this wallet'), ('VisaOver', 'Enter passport and visa')]) {
    testWidgets('Whoever sent it with the keyboard is not at “$next” afterwards', (tester) async {
      await show(tester, size: computer);
      await open(tester);
      await pay(tester, british);
      gateway.maya.status = status;
      await comeBack(tester);

      await tabTo(tester, 'Send back what is left');
      await press(tester, LogicalKeyboardKey.enter);
      await tabTo(tester, 'Send ₹5,000.00 back');
      await press(tester, LogicalKeyboardKey.enter);
      expect(find.text('Sent ₹5,000.00 back.'), findsOneWidget);
      expect(atTheKeyboard(tester), isNull, reason: 'the button that led here is gone, and another one does something else');

      gateway.asked.clear();
      await press(tester, LogicalKeyboardKey.enter);
      expect([find.text(next).evaluate().length, gateway.asked.length], [1, 0], reason: 'pressed once more, Enter does nothing');
    });
  }

  testWidgets('Whoever goes back before the answer sees their wallet once it is known', (tester) async {
    await goThere(tester);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Send ₹5,000.00 back');
    await tap(tester, 'Back');
    expect(usable(tester, 'Checking your wallet…'), isFalse);
    held.complete();
    await tester.pumpAndSettle();

    expect(find.text('₹0.00'), findsOneWidget);
    expect(find.text('Sent ₹5,000.00 back.'), findsNothing, reason: 'they see it');
  });

  testWidgets('An answer that comes while they are leaving closes nothing else', (tester) async {
    await goThere(tester);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Send ₹5,000.00 back');
    await tester.tap(find.text('Back'));
    await tester.pump(); // the page is on its way out, and not gone yet
    held.complete();
    await tester.pumpAndSettle();

    expect(find.text('₹0.00'), findsOneWidget);
    expect(find.text('Sent ₹5,000.00 back.'), findsNothing, reason: 'they see it');
  });

  testWidgets('Whoever goes back without an answer sees what became of it', (tester) async {
    await goThere(tester);
    gateway.loseNextAnswer = true;
    await tap(tester, 'Send ₹5,000.00 back');
    await tap(tester, 'Back');

    expect(find.text('₹0.00'), findsOneWidget);
    expect(find.text('−₹5,000.00'), findsOneWidget);
  });

  testWidgets('Whoever goes back while it is worked out hears no more of it', (tester) async {
    await show(tester);
    await open(tester);
    await pay(tester, british);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Send back what is left');
    await tap(tester, 'Back');
    held.complete();
    await tester.pumpAndSettle();

    expect(find.text('₹5,000.00'), findsOneWidget);
    expect(usable(tester, 'Pay a test shop'), isTrue);
  });

  for (final (at, press) in [('when it is opened', 'Send back what is left'), ('when it is sent', 'Send ₹5,000.00 back')]) {
    testWidgets('Whoever was signed out is told so $at', (tester) async {
      await show(tester);
      await open(tester);
      await pay(tester, british);
      if (press != 'Send back what is left') {
        await tap(tester, 'Send back what is left');
      }
      gateway.signEverybodyOut();
      await tap(tester, press);

      expect(find.text('You were signed out'), findsOneWidget);
      expect(find.textContaining('It goes to the cards it came from'), findsNothing);
    });
  }
}
