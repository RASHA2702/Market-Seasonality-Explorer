import 'dart:async';

import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';
import 'package:wallet_app/data/money.dart';

import 'on_screen.dart';
import 'pretend_gateway.dart';

/// Saying how much to add, and seeing what that costs.
void main() {
  setUp(() => gateway = PretendGateway());

  Future<void> goThere(WidgetTester tester, {Size size = phone}) async {
    await show(tester, size: size);
    await open(tester);
    await tap(tester, 'Add money');
  }

  TextField field(WidgetTester tester) => tester.widget<TextField>(find.byType(TextField));

  String? chosen(WidgetTester tester) => tester.widget<RadioGroup<String>>(find.byType(RadioGroup<String>)).groupValue;

  testWidgets('What it costs is shown before anybody agrees to it', (tester) async {
    await goThere(tester);
    expect(find.text('With a card from your own country. You see what it costs before you agree to anything.'), findsOneWidget);
    expect(find.text('From ₹500 to ₹2,00,000. 2,00,000 is how India writes 200,000.'), findsOneWidget);
    await type(tester, 'Amount', '5000');
    await tap(tester, 'British pounds');
    await tap(tester, 'See what it costs');

    expect(jsonOf(gateway.asked.single), {'amount': '5000.00', 'currency': 'GBP'});
    expect(find.text('GBP 48.04'), findsOneWidget);
    expect(find.text('That is all we charge. This price holds until 21:25.'), findsOneWidget);
    for (final (what, amount) in const [
      ('You get', '₹5,000.00'),
      ('Our fee (2%)', '₹100.00'),
      ('Tax on the fee (18%)', '₹18.00'),
      ('Together', '₹5,118.00'),
      ('Exchange rate', 'GBP 1 = ₹106.5508'),
    ]) {
      expect(
        find.descendant(
          of: find.ancestor(of: find.text(what), matching: find.byType(Wrap)),
          matching: find.text(amount),
        ),
        findsOneWidget,
        reason: what,
      );
    }
    expect(gateway.maya.balance.isZero, isTrue);
  });

  testWidgets('Whoever goes back from the price finds what they had entered, and can ask again', (tester) async {
    await goThere(tester);
    await type(tester, 'Amount', '1500');
    await tap(tester, 'Euros');
    await tap(tester, 'See what it costs');
    await tap(tester, 'Back');

    expect(typed(tester, 'Amount'), '1500');
    expect(chosen(tester), 'EUR');
    await tap(tester, 'See what it costs');
    expect(find.text('Your card pays'), findsOneWidget);
    await tap(tester, 'Back');
    await tap(tester, 'Back');
    expect(find.text('Nothing in it yet'), findsOneWidget);
  });

  testWidgets('There is a currency to start with, and only those the gateway takes', (tester) async {
    await goThere(tester);

    expect(chosen(tester), 'USD');
    expect(
      [
        for (final name in ['US dollars', 'British pounds', 'Euros', 'Australian dollars', 'Canadian dollars'])
          find.text(name).evaluate().length,
      ],
      [1, 1, 1, 1, 1],
    );
  });

  testWidgets('An amount is a tap away, if it fits', (tester) async {
    gateway.cards.mostInAMonth = const Money(Money.rupee, 500000);
    await goThere(tester);

    expect([find.text('₹2,000').evaluate().length, find.text('₹5,000').evaluate().length], [1, 1]);
    expect(find.text('₹10,000'), findsNothing);
    await tap(tester, '₹5,000');
    expect(typed(tester, 'Amount'), '5000');
    await tap(tester, 'See what it costs');
    expect(find.text('USD 61.01'), findsOneWidget);
  });

  testWidgets('What cannot be is said beside the amount, and nothing is asked of the gateway', (tester) async {
    await goThere(tester);

    for (final (entered, said) in const [
      ('', 'Enter an amount like ₹1,500.00.'),
      ('12,50', 'Enter an amount like ₹1,500.00.'),
      ('499.99', 'Enter ₹500.00 or more.'),
      ('2,00,000.01', 'This wallet may hold ₹2,00,000.00. Enter ₹2,00,000.00 or less.'),
    ]) {
      await type(tester, 'Amount', entered);
      expect(find.text(said), findsNothing, reason: 'nobody is corrected while typing');
      await pressEnter(tester);
      expect(find.text(said), findsOneWidget, reason: entered);
    }
    await tap(tester, '₹2,000');
    expect(find.textContaining('Enter ₹2,00,000.00 or less.'), findsNothing, reason: 'another amount was chosen');
    expect(gateway.asked, isEmpty);
  });

  testWidgets('The keyboard for numbers comes up at once only where there is room for it', (tester) async {
    await goThere(tester);
    expect(tester.testTextInput.isVisible, isFalse, reason: 'it would cover what a phone shows');
    await tester.tap(find.byType(TextField));
    await tester.pumpAndSettle();
    expect(tester.testTextInput.setClientArgs!['inputType'], containsPair('name', 'TextInputType.number'));
    expect(tester.testTextInput.setClientArgs!['inputType'], containsPair('decimal', true));
    expect(tester.testTextInput.setClientArgs!, isNot(contains('autofill')), reason: 'no browser offers an amount from before');
    expect(find.text('₹ '), findsOneWidget, reason: 'nobody has to type the currency');
    await type(tester, 'Amount', '1' * 30);
    expect(typed(tester, 'Amount'), '1' * 20);
    await tap(tester, 'Back');

    await show(tester, size: computer);
    await tap(tester, 'Add money');
    expect(tester.testTextInput.isVisible, isTrue);
  });

  testWidgets('With a full wallet there is nothing to enter, and it says so', (tester) async {
    gateway.moveElsewhere(20000000);
    await goThere(tester);

    expect(find.text('This wallet is full. It may hold ₹2,00,000.00.'), findsOneWidget);
    expect([find.byType(TextField).evaluate(), find.text('See what it costs').evaluate()], [isEmpty, isEmpty]);
    await tap(tester, 'Back');
    expect(find.text('₹2,00,000.00'), findsOneWidget);
  });

  testWidgets('While it is worked out nothing can be changed', (tester) async {
    await goThere(tester);
    await type(tester, 'Amount', '5000');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'See what it costs');

    expect([usable(tester, 'Working it out…'), usable(tester, '₹2,000'), field(tester).enabled], [false, false, false]);
    await tester.tap(find.text('Euros'), warnIfMissed: false);
    await tester.pumpAndSettle();
    expect(chosen(tester), 'USD');
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('USD 61.01'), findsOneWidget);
    expect(gateway.asked, hasLength(1));
  });

  for (final (answer, slow) in const [('at once', false), ('after a while', true)]) {
    testWidgets('Two quick presses ask once, also if the answer comes $answer', (tester) async {
      await goThere(tester);
      await type(tester, 'Amount', '5000');
      final held = Completer<void>();
      gateway.holdNextAnswer = slow ? held : null;

      await tester.tap(find.text('See what it costs'));
      await tester.tap(find.text('See what it costs')); // before the button can show that it was pressed
      await tester.pumpAndSettle();
      held.complete();
      await tester.pumpAndSettle();

      expect(gateway.asksFor('POST', '/v1/wallet/top-ups'), hasLength(1));
      expect(find.text('USD 61.01'), findsOneWidget);
    });
  }

  testWidgets('If the gateway knows more than was read here, it is said what still fits', (tester) async {
    await goThere(tester);
    await type(tester, 'Amount', '5000');
    gateway.moveElsewhere(19700000);
    await tap(tester, 'See what it costs');

    expect(find.text('This wallet may hold ₹2,00,000.00. Enter ₹3,000.00 or less.'), findsOneWidget);
    expect(find.textContaining('That is more than you can add now.'), findsNothing, reason: 'it is said beside the amount already');
    await type(tester, 'Amount', '3000');
    expect(find.text('From ₹500 to ₹3,000.'), findsOneWidget);
    await tap(tester, 'See what it costs');
    expect(find.text('USD 36.61'), findsOneWidget);
  });

  testWidgets('If the wallet is full meanwhile, there is nothing to enter any more, and it says so', (tester) async {
    await goThere(tester);
    await type(tester, 'Amount', '5000');
    gateway.moveElsewhere(20000000);
    await tap(tester, 'See what it costs');

    expect(find.text('This wallet is full. It may hold ₹2,00,000.00.'), findsOneWidget);
    expect(find.byType(TextField), findsNothing);
  });

  for (final (what, fail, said) in <(String, void Function(), String)>[
    ('no answer comes', () => gateway.offline = true, 'No answer came. Check your connection, then try again.'),
    (
      'there is no rate',
      () => gateway.answerOnceWith = PretendGateway.refusal('PRICE_STALE', 503),
      'There is no exchange rate just now. Try again in a few minutes.',
    ),
  ]) {
    testWidgets('If $what, that is said after one try, and it can be tried again', (tester) async {
      final handle = tester.ensureSemantics();
      await goThere(tester);
      await type(tester, 'Amount', '5000');
      fail();
      await tap(tester, 'See what it costs');

      expect(readOut(), [said]);
      expect(gateway.asked, hasLength(1));
      gateway.offline = false;
      final held = gateway.holdNextAnswer = Completer<void>();
      await tap(tester, 'See what it costs');
      expect(find.text(said), findsNothing, reason: 'that was about the try before');
      held.complete();
      await tester.pumpAndSettle();
      expect(find.text('USD 61.01'), findsOneWidget);
      handle.dispose();
    });
  }

  testWidgets('If the wallet was frozen meanwhile, the page at the start says so', (tester) async {
    await goThere(tester);
    await type(tester, 'Amount', '5000');
    gateway.maya.frozenByUsAt = DateTime(2026, 12, 28, 21);
    await tap(tester, 'See what it costs');

    expect(find.byType(TextField), findsNothing);
    expect(find.textContaining('We froze this wallet today.'), findsOneWidget);
  });

  testWidgets('Whoever was signed out is told so', (tester) async {
    await goThere(tester);
    await type(tester, 'Amount', '5000');
    gateway.signEverybodyOut();
    await tap(tester, 'See what it costs');

    expect(find.byType(TextField), findsNothing);
    expect(find.text('You were signed out'), findsOneWidget);
  });

  testWidgets('Whoever goes back while it is worked out stays where they went', (tester) async {
    await goThere(tester);
    await type(tester, 'Amount', '5000');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'See what it costs');
    await tester.tap(find.text('Back'));
    await tester.pump(); // the page is on its way out, and not gone yet
    held.complete();
    await tester.pumpAndSettle();

    expect(find.text('Nothing in it yet'), findsOneWidget);
    expect(find.text('Your card pays'), findsNothing);
  });
}
