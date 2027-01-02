import 'dart:async';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';

import 'on_screen.dart';
import 'pretend_cards.dart';
import 'pretend_gateway.dart';

/// Agreeing to a price, and paying it with a card.
void main() {
  setUp(() => gateway = PretendGateway());

  const fields = ['Card number', 'Expiry date', 'Security code'];

  /// Maya has said that she wants to add ₹5,000, with a card in dollars if nothing else is said.
  Future<void> goThere(WidgetTester tester, {Size size = phone, double textScale = 1, String currency = 'US dollars'}) async {
    await show(tester, size: size, textScale: textScale);
    await open(tester);
    await askWhatItCosts(tester, '5000', currency: currency);
    gateway.asked.clear();
  }

  bool canType(WidgetTester tester, String label) => tester.widget<TextField>(find.widgetWithText(TextField, label)).enabled!;

  Iterable<Object?> cardsAsked() =>
      gateway.asked.where((request) => request.url.path.endsWith('/card')).map((request) => jsonOf(request)['number']);

  testWidgets('A card pays, and the money is in the wallet', (tester) async {
    await goThere(tester);
    await enterCard(tester, american);
    await tap(tester, 'Pay USD 61.01');

    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
    expect(find.text('₹5,000.00'), findsOneWidget);
    expect(find.text('+₹5,000.00'), findsOneWidget);
    expect(find.text('Visa ending in 0001'), findsOneWidget);
    expect(find.text('Pay a test shop'), findsOneWidget);
    expect(jsonOf(gateway.asked.first), {'number': american, 'expiryMonth': 12, 'expiryYear': 2029, 'securityCode': '123'});
  });

  testWidgets('What is typed stands as it does on a card', (tester) async {
    await goThere(tester);
    await enterCard(tester, american, expiry: '429', securityCode: '1a2345');

    expect([for (final field in fields) typed(tester, field)], ['4000 0084 0000 0001', '04/29', '1234']);
  });

  testWidgets('No phone and no browser offers a real card, or learns one', (tester) async {
    await goThere(tester);

    for (final label in fields) {
      await tester.tap(find.widgetWithText(TextField, label));
      await tester.pumpAndSettle();
      final asks = tester.testTextInput.setClientArgs!;
      expect(asks, isNot(contains('autofill')), reason: label);
      expect([asks['autocorrect'], asks['enableSuggestions']], [false, false], reason: label);
      expect(asks['inputType'], containsPair('name', 'TextInputType.number'), reason: label);
      expect(asks['obscureText'], isFalse, reason: 'a browser would take it for a password');
    }
  });

  testWidgets('Enter goes from field to field, and pays at the last', (tester) async {
    await goThere(tester);
    await tester.tap(find.widgetWithText(TextField, 'Card number'));
    for (final typed in [american, '1229', '123']) {
      tester.testTextInput.enterText(typed);
      await tester.pumpAndSettle();
      expect(cardsAsked(), isEmpty);
      await pressEnter(tester);
    }

    expect(cardsAsked(), [american]);
    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
  });

  testWidgets('On a computer somebody can type the number at once, on a phone they see the price first', (tester) async {
    await goThere(tester);
    expect(tester.testTextInput.isVisible, isFalse);
    await tap(tester, 'Back');
    await tap(tester, 'Back');
    await goThere(tester, size: computer);
    expect(tester.testTextInput.isVisible, isTrue);
  });

  testWidgets('What is wrong with a card is said beside it, all at once, and nothing is asked of the gateway', (tester) async {
    const wrong = [
      'Enter the number of one of the cards to try. Real cards are not taken.',
      'Enter the month and the year, such as 04/29.',
      'Enter the 3 digits.',
    ];
    List<int> said() => [for (final text in wrong) find.text(text).evaluate().length];

    await goThere(tester);
    expect(said(), [0, 0, 0]);
    await tap(tester, 'Pay USD 61.01');
    expect(said(), [1, 1, 1]);
    await type(tester, 'Card number', '4242');
    expect(said(), [0, 1, 1], reason: 'only what is typed again');
    await type(tester, 'Expiry date', '1');
    expect(said(), [0, 0, 1]);
    await type(tester, 'Security code', '1');
    expect(said(), [0, 0, 0]);
    await tap(tester, 'Pay USD 61.01');
    expect(said(), [1, 1, 1]);
    expect(gateway.asked, isEmpty, reason: 'it may be the number of a real card');

    await tap(tester, 'Fill in a test card');
    expect(said(), [0, 0, 0]);
  });

  for (final (label, wrong) in const [('Card number', '4242'), ('Expiry date', '1329'), ('Security code', '12')]) {
    testWidgets('A card with nothing wrong but its ${label.toLowerCase()} is not sent either', (tester) async {
      await goThere(tester);
      await enterCard(tester, american);
      await type(tester, label, wrong);
      await tap(tester, 'Pay USD 61.01');

      expect(gateway.asked, isEmpty);
    });
  }

  testWidgets('A test card is a tap away, and the button to pay with it comes into sight', (tester) async {
    await goThere(tester, size: smallPhone);
    expect(find.text('4000 0084 0000 0001'), findsOneWidget, reason: 'as it stands on a card');
    for (final (choose, number) in [
      ('Fill in a test card', '4000 0082 6000 0000'),
      ('From Germany: the bank asks for a code, then approves', '4000 0027 6000 3184'),
    ]) {
      await tap(tester, choose);
      expect([for (final field in fields) typed(tester, field)], [number, '12/29', '123']);
      final button = tester.getRect(find.widgetWithText(FilledButton, 'Pay USD 61.01'));
      expect([button.top, smallPhone.height - button.bottom], [greaterThan(0), greaterThan(0)], reason: choose);
    }

    await tap(tester, 'Pay USD 61.01');
    expect(find.text('Your bank wants a code'), findsOneWidget);
  });

  testWidgets('As long as the cards to try could not be read, there is none to fill in', (tester) async {
    await goThere(tester);
    await enterCard(tester, german);
    await tap(tester, 'Pay USD 61.01');
    await tap(tester, 'Back to my wallet');
    await tap(tester, 'Sign out');
    final sent = await gateway.model.signIn(gateway.maya.email, gateway.maya.password);
    gateway.answersLeft = 1;
    await gateway.model.enterCode(sent, gateway.code);
    await tester.pumpAndSettle();
    gateway
      ..answersLeft = null
      ..offline = false;
    await tap(tester, 'Enter the code');
    await tap(tester, 'Use another card');

    expect(find.text('Your card pays'), findsOneWidget);
    expect([find.text('Our fee').evaluate().length, find.text('Tax on the fee').evaluate().length], [1, 1], reason: 'without a percentage');
    expect(usable(tester, 'Fill in a test card'), isFalse);
  });

  testWidgets('The date and the code stand beside each other if there is room, and below each other if there is none', (tester) async {
    Offset at(String label) => tester.getTopLeft(find.widgetWithText(TextField, label));

    await goThere(tester);
    expect(at('Security code').dy, at('Expiry date').dy);
    await show(tester, size: smallPhone, textScale: 2);
    await tester.pumpAndSettle();
    expect(at('Security code').dy, greaterThan(at('Expiry date').dy));
  });

  testWidgets('While the bank is asked nothing can be changed', (tester) async {
    await goThere(tester);
    await enterCard(tester, american);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Pay USD 61.01');

    expect([usable(tester, 'Asking your bank…'), usable(tester, 'Fill in a test card')], [false, false]);
    expect([for (final field in fields) canType(tester, field)], [false, false, false]);
    await tester.tap(find.text('From Australia: approved at once'), warnIfMissed: false);
    await tester.pumpAndSettle();
    expect(typed(tester, 'Card number'), '4000 0084 0000 0001');
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
  });

  testWidgets('Two quick presses are one payment', (tester) async {
    await goThere(tester);
    await enterCard(tester, american);
    await tester.ensureVisible(find.text('Pay USD 61.01'));
    await tester.pumpAndSettle();

    await tester.tap(find.text('Pay USD 61.01'));
    await tester.tap(find.text('Pay USD 61.01')); // before the button can show that it was pressed
    await tester.pumpAndSettle();

    expect(cardsAsked(), hasLength(1));
    expect(gateway.maya.balance.toGateway(), '5000.00');
  });

  testWidgets('A card that is refused can be changed, and from then on there is a way to the wallet, not to another amount', (
    tester,
  ) async {
    final handle = tester.ensureSemantics();
    await goThere(tester);
    expect(find.text('Back'), findsOneWidget);
    await enterCard(tester, indian);
    await tap(tester, 'Pay USD 61.01');

    const said = 'This card is from India. Use one from another country. Nothing was charged.';
    expect(readOut(), [said]);
    expect([find.text('Back').evaluate().length, find.text('Back to my wallet').evaluate().length], [0, 1]);
    await enterCard(tester, american);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Pay USD 61.01');
    expect(find.text(said), findsNothing, reason: 'that was about the card before');
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('₹5,000.00'), findsOneWidget);
    handle.dispose();
  });

  testWidgets('Whoever goes back without paying has asked nothing more of the gateway', (tester) async {
    await goThere(tester);
    await tap(tester, 'Back');

    expect(find.text('See what it costs'), findsOneWidget);
    expect(gateway.asked, isEmpty);
  });

  testWidgets('Whoever leaves after a refusal is at their wallet at once', (tester) async {
    await goThere(tester);
    await enterCard(tester, american, expiry: '0126');
    await tap(tester, 'Pay USD 61.01');
    expect(find.text('The card cannot be used with this date. Check the month and the year.'), findsOneWidget);
    await tap(tester, 'Back to my wallet');

    expect(find.text('Nothing in it yet'), findsOneWidget);
    expect(usable(tester, 'Add money'), isTrue);
  });

  testWidgets('A price that no longer holds is asked for again, and nobody pays one they have not seen', (tester) async {
    final handle = tester.ensureSemantics();
    await goThere(tester);
    await enterCard(tester, american);
    gateway
      ..now = gateway.now.add(const Duration(minutes: 11))
      ..cards.rates['USD'] = (inward: 850000, back: 867000);
    await tap(tester, 'Pay USD 61.01');

    expect(readOut(), ['That price was held until 21:25. Here is the new one.']);
    expect(find.text('USD 60.22'), findsOneWidget);
    expect(find.text('USD 1 = ₹85.0000'), findsOneWidget);
    expect(find.text('That is all we charge. This price holds until 21:36.'), findsOneWidget);
    expect(gateway.maya.balance.isZero, isTrue);
    await tap(tester, 'Pay USD 60.22');
    expect(find.text('₹5,000.00'), findsOneWidget);
    expect(cardsAsked(), hasLength(2));
    handle.dispose();
  });

  testWidgets('Whoever uses the keyboard is at no button for a price they have not seen', (tester) async {
    await goThere(tester, size: computer);
    await enterCard(tester, american);
    gateway
      ..now = gateway.now.add(const Duration(minutes: 11))
      ..cards.rates['USD'] = (inward: 850000, back: 867000);
    await tabTo(tester, 'Pay USD 61.01');
    await press(tester, LogicalKeyboardKey.enter);

    expect([find.text('Pay USD 60.22').evaluate().length, atTheKeyboard(tester)], [1, null]);
    await press(tester, LogicalKeyboardKey.enter);
    expect(cardsAsked(), hasLength(1));
  });

  testWidgets('If the new price cannot be had either, that is said and it can be tried again', (tester) async {
    await goThere(tester);
    await enterCard(tester, american);
    gateway
      ..now = gateway.now.add(const Duration(minutes: 11))
      ..answersLeft = 1;
    await tap(tester, 'Pay USD 61.01');
    expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);
    expect(find.textContaining('it cannot be charged twice'), findsNothing, reason: 'the card was refused, which is clear');

    gateway
      ..answersLeft = null
      ..offline = false;
    await tap(tester, 'Pay USD 61.01');
    expect(find.text('That price was held until 21:25. Here is the new one.'), findsOneWidget);
    await tap(tester, 'Pay USD 61.01');
    expect(find.text('₹5,000.00'), findsOneWidget);
  });

  testWidgets('A price that somebody replaced elsewhere is asked for again as well, for the same amount and currency', (tester) async {
    await goThere(tester, currency: 'British pounds');
    await enterCard(tester, british);
    final offers = gateway.maya.topUps..clear();
    await tap(tester, 'Pay GBP 48.04');

    expect(find.textContaining('Here is the new one.'), findsOneWidget);
    expect(offers, hasLength(1));
    expect(jsonOf(gateway.asksFor('POST', '/v1/wallet/top-ups').single), {'amount': '5000.00', 'currency': 'GBP'});
  });

  testWidgets('If the answer is lost, the same card can only be sent again, and pays once', (tester) async {
    final handle = tester.ensureSemantics();
    await goThere(tester);
    await enterCard(tester, american);
    gateway.loseNextAnswer = true;
    await tap(tester, 'Pay USD 61.01');

    expect(readOut(), ['No answer came, so it is not clear yet whether your card was charged. Try again: it cannot be charged twice.']);
    expect([for (final field in fields) canType(tester, field)], [false, false, false]);
    expect(usable(tester, 'Fill in a test card'), isFalse);
    await tester.tap(find.text('From Australia: approved at once'), warnIfMissed: false);
    await tester.pumpAndSettle();
    expect(typed(tester, 'Card number'), '4000 0084 0000 0001');
    await tap(tester, 'Try again');

    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
    expect(cardsAsked(), [american, american]);
    expect(gateway.maya.balance.toGateway(), '5000.00');
    handle.dispose();
  });

  for (final (code, status, said) in const [
    ('TOO_MANY_REQUESTS', 429, 'That was a lot in a short time. Wait a minute, then try again.'),
    ('WALLET_BUSY', 503, 'The wallet is busy. Try again in a moment.'),
  ]) {
    testWidgets('A second try that is refused with $code leaves the first one open', (tester) async {
      await goThere(tester);
      await enterCard(tester, american);
      gateway.loseNextAnswer = true;
      await tap(tester, 'Pay USD 61.01');
      gateway.answerOnceWith = PretendGateway.refusal(code, status);
      await tap(tester, 'Try again');

      expect(find.text(said), findsOneWidget);
      expect(find.textContaining('it cannot be charged twice'), findsOneWidget);
      expect(canType(tester, 'Card number'), isFalse);
      await tap(tester, 'Try again');
      expect(find.text('Added ₹5,000.00.'), findsOneWidget);
      expect(gateway.maya.balance.toGateway(), '5000.00');
    });

    testWidgets('A first try that is refused with $code is only that', (tester) async {
      await goThere(tester);
      await enterCard(tester, american);
      gateway.answerOnceWith = PretendGateway.refusal(code, status);
      await tap(tester, 'Pay USD 61.01');

      expect(find.text(said), findsOneWidget);
      expect(find.textContaining('it cannot be charged twice'), findsNothing);
      expect(canType(tester, 'Card number'), isTrue);
    });
  }

  testWidgets('If the first try did not arrive and the card is refused then, another one can be used', (tester) async {
    await goThere(tester);
    await enterCard(tester, indian);
    gateway.offline = true;
    await tap(tester, 'Pay USD 61.01');
    expect(find.textContaining('it cannot be charged twice'), findsOneWidget);
    gateway.offline = false;
    await tap(tester, 'Try again');

    expect(find.textContaining('This card is from India.'), findsOneWidget);
    expect(find.textContaining('it cannot be charged twice'), findsNothing);
    expect([for (final field in fields) canType(tester, field)], [true, true, true]);
    await enterCard(tester, american);
    await tap(tester, 'Pay USD 61.01');
    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
  });

  testWidgets('Whoever leaves before the answer sees their wallet once it is known', (tester) async {
    await goThere(tester);
    await enterCard(tester, american);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Pay USD 61.01');
    await tap(tester, 'Back to my wallet');

    expect(usable(tester, 'Checking your wallet…'), isFalse);
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('₹5,000.00'), findsOneWidget);
    expect(usable(tester, 'Pay a test shop'), isTrue);
    expect(find.text('Added ₹5,000.00.'), findsNothing, reason: 'they see it');
  });

  testWidgets('An answer that comes while they are leaving opens nothing over their wallet', (tester) async {
    await goThere(tester);
    await enterCard(tester, german);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Pay USD 61.01');
    await tester.tap(find.text('Back to my wallet'));
    await tester.pump(); // the page is on its way out, and not gone yet
    held.complete();
    await tester.pumpAndSettle();

    expect(find.text('Code from your bank'), findsNothing);
    expect(find.text('Enter the code'), findsOneWidget, reason: 'they go on from there when they want to');
  });

  testWidgets('Whoever leaves without an answer sees what became of it', (tester) async {
    await goThere(tester);
    await enterCard(tester, american);
    gateway.loseNextAnswer = true;
    await tap(tester, 'Pay USD 61.01');
    await tap(tester, 'Back to my wallet');

    expect(find.text('₹5,000.00'), findsOneWidget);
    expect(usable(tester, 'Pay a test shop'), isTrue);
  });

  testWidgets('If the wallet was frozen meanwhile, the page at the start says so', (tester) async {
    await goThere(tester);
    await enterCard(tester, american);
    gateway.maya.frozenByUsAt = DateTime(2026, 12, 28, 21);
    await tap(tester, 'Pay USD 61.01');

    expect(find.byType(TextField), findsNothing);
    expect(find.textContaining('We froze this wallet today.'), findsOneWidget);
    expect(gateway.maya.balance.isZero, isTrue);
  });

  testWidgets('If there is no room any more, that is said, and nothing was charged', (tester) async {
    await goThere(tester);
    await enterCard(tester, american);
    gateway.moveElsewhere(19700000);
    await tap(tester, 'Pay USD 61.01');

    expect(find.text('That is more than you can add now. Nothing was charged. Start again with less.'), findsOneWidget);
    await tap(tester, 'Back to my wallet');
    expect(find.text('₹1,97,000.00'), findsOneWidget);
  });

  testWidgets('Whoever was signed out is told so', (tester) async {
    await goThere(tester);
    await enterCard(tester, american);
    gateway.signEverybodyOut();
    await tap(tester, 'Pay USD 61.01');

    expect(find.byType(TextField), findsNothing);
    expect(find.text('You were signed out'), findsOneWidget);
  });
}
