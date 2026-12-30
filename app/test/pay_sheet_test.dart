import 'dart:async';

import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';

import 'on_screen.dart';
import 'pretend_gateway.dart';

/// The sheet in which test money is added, or a test shop paid.
void main() {
  setUp(() => gateway = PretendGateway());

  testWidgets('Test money is added with a few taps, and then listed', (tester) async {
    await show(tester);
    await open(tester);

    await tap(tester, 'Add test money');
    expect(find.text('You can add ₹2,00,000.00 or less.'), findsOneWidget);
    expect(find.text('Add'), findsOneWidget, reason: 'there is no amount yet');
    await tap(tester, '₹2,000');
    await tap(tester, 'Add ₹2,000.00');

    expect(find.byType(TextField), findsNothing);
    expect(find.text('₹2,000.00'), findsOneWidget);
    expect(find.text('Today'), findsOneWidget);
    expect(find.text('Test money'), findsOneWidget);
    expect(find.text('21:15'), findsOneWidget);
    expect(find.text('+₹2,000.00'), findsOneWidget);
    expect(find.text('Added ₹2,000.00.'), findsOneWidget);
    expect(find.text('Pay a test shop'), findsOneWidget);
  });

  testWidgets('A shop is paid what it costs there, or what is typed', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '1,000');

    await tap(tester, 'Pay a test shop');
    expect(find.text('Pay ₹20.00'), findsOneWidget);
    expect(find.text('You have ₹1,000.00.'), findsOneWidget);
    await tap(tester, 'Meera’s Thali House');
    expect(find.text('Pay ₹250.00'), findsOneWidget);
    await tester.enterText(find.byType(TextField), '262.50');
    await tester.pump();
    await tap(tester, 'Pay ₹262.50');

    expect(find.text('₹737.50'), findsOneWidget);
    expect(find.text('Paid ₹262.50 to Meera’s Thali House.'), findsOneWidget);
    expect(find.text('−₹262.50'), findsOneWidget);
    expect(
      tester.getTopLeft(find.text('−₹262.50')).dy,
      lessThan(tester.getTopLeft(find.text('+₹1,000.00')).dy),
      reason: 'the latest first',
    );
    Color? colour(String amount) => tester.widget<Text>(find.text(amount)).style!.color;
    expect(colour('+₹1,000.00'), isNot(colour('−₹262.50')), reason: 'they can be told apart at a glance');
  });

  testWidgets('What cannot be is said beside the amount, and nothing is asked of the gateway', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    final asked = gateway.asked.length;

    await tap(tester, 'Pay a test shop');
    for (final (typed, said) in [
      ('100.01', 'You have ₹100.00. Enter that or less.'),
      ('', 'Enter an amount like ₹1,500.00.'),
      ('12,50', 'Enter an amount like ₹1,500.00.'),
      ('0', 'Enter more than ₹0.'),
    ]) {
      await tester.enterText(find.byType(TextField), typed);
      await tester.pumpAndSettle();
      expect(find.text(said), findsNothing, reason: 'nobody is corrected while typing');
      await tester.testTextInput.receiveAction(TextInputAction.done);
      await tester.pumpAndSettle();
      expect(find.text(said), findsOneWidget, reason: typed);
    }
    expect(find.text('Pay'), findsOneWidget, reason: 'the button names no amount when it is nothing');
    await tap(tester, 'Close');
    await tap(tester, 'Add test money');
    await enter(tester, '1,99,900.01');

    expect(find.text('This wallet may hold ₹2,00,000.00. Enter ₹1,99,900.00 or less.'), findsOneWidget);
    expect(gateway.asked, hasLength(asked));
  });

  testWidgets('An amount that is chosen instead takes the fault of the typed one away', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '12,50');
    expect(find.text('Enter an amount like ₹1,500.00.'), findsOneWidget);

    await tap(tester, '₹500');

    expect(find.text('Enter an amount like ₹1,500.00.'), findsNothing);
    expect(find.text('Add ₹500.00'), findsOneWidget);
  });

  testWidgets('The keyboard for numbers comes up at once, unless there are shops to choose from first', (tester) async {
    await show(tester);
    await open(tester);

    await tap(tester, 'Add test money');
    expect(tester.testTextInput.isVisible, isTrue);
    expect(tester.testTextInput.setClientArgs!['inputType'], containsPair('name', 'TextInputType.number'));
    expect(tester.testTextInput.setClientArgs!['inputType'], containsPair('decimal', true));
    expect(find.text('₹ '), findsOneWidget, reason: 'nobody has to type the currency');
    await enter(tester, '1000');

    await tap(tester, 'Pay a test shop');
    expect(tester.testTextInput.isVisible, isFalse);
    await tester.enterText(find.byType(TextField), '1' * 30);
    expect(tester.widget<TextField>(find.byType(TextField)).controller!.text, '1' * 20);
  });

  testWidgets('The keyboard of a phone covers nothing of the sheet', (tester) async {
    await show(tester);
    await open(tester);
    tester.view.viewInsets = const FakeViewPadding(bottom: 336);

    await tap(tester, 'Add test money');

    expect(tester.getRect(find.widgetWithText(TextButton, 'Close')).bottom, lessThanOrEqualTo(phone.height - 336));
  });

  testWidgets('It comes from below on a phone, and in the middle of a computer’s screen', (tester) async {
    await show(tester);
    await open(tester);
    await tap(tester, 'Add test money');
    expect([find.byType(BottomSheet).evaluate().length, find.byType(Dialog).evaluate().length], [1, 0]);
    await tap(tester, 'Close');

    await show(tester, size: computer);
    await tap(tester, 'Add test money');
    expect([find.byType(BottomSheet).evaluate().length, find.byType(Dialog).evaluate().length], [0, 1]);
  });

  testWidgets('Each thing that is done is said at once, not after the one before it', (tester) async {
    Future<void> aMoment() async {
      for (var frame = 0; frame < 10; frame++) {
        await tester.pump(const Duration(milliseconds: 100));
      }
    }

    await show(tester);
    await open(tester);
    for (final amount in ['100', '200']) {
      await tester.tap(find.text('Add test money'));
      await aMoment();
      await tester.enterText(find.byType(TextField), amount);
      await tester.testTextInput.receiveAction(TextInputAction.done);
      await aMoment();
      expect(find.text('Added ₹$amount.00.'), findsOneWidget);
    }

    expect(find.text('Added ₹100.00.'), findsNothing);
  });

  testWidgets('Two quick presses are one payment', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Pay a test shop');

    await tester.tap(find.text('Pay ₹20.00'));
    await tester.tap(find.text('Pay ₹20.00')); // before the button can show that it was pressed
    await tester.pumpAndSettle();

    expect(gateway.asksFor('POST', '/v1/sandbox/wallet/payments'), hasLength(1));
    expect(gateway.maya.balance.toGateway(), '80.00');
  });

  testWidgets('While it is sent nothing can be changed, and the page behind stays as it is', (tester) async {
    await show(tester, size: computer);
    await open(tester);
    await add(tester, '100');
    for (final (what, behind, send, sending, other) in const [
      ('Add test money', 'Pay a test shop', 'Add ₹500.00', 'Adding…', '₹5,000'),
      ('Pay a test shop', 'Add test money', 'Pay ₹20.00', 'Paying…', 'Meera’s Thali House'),
    ]) {
      await tap(tester, what);
      if (find.text('₹500').evaluate().isNotEmpty) {
        await tap(tester, '₹500');
      }
      final amount = tester.widget<TextField>(find.byType(TextField)).controller!.text;
      final held = gateway.holdNextAnswer = Completer<void>();
      await tap(tester, send);

      expect(usable(tester, sending), isFalse);
      expect(tester.widget<TextField>(find.byType(TextField)).enabled, isFalse);
      await tester.tap(find.text(other), warnIfMissed: false);
      await tester.pumpAndSettle();
      expect(tester.widget<TextField>(find.byType(TextField)).controller!.text, amount);
      expect(usable(tester, behind), isTrue, reason: 'it would flicker otherwise');
      held.complete();
      await tester.pumpAndSettle();
      expect(find.byType(TextField), findsNothing);
    }
    expect(gateway.maya.balance.toGateway(), '580.00');
  });

  testWidgets('A full wallet says so', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '2,00,000');

    await tap(tester, 'Add test money');

    expect(find.text('This wallet is full. It may hold ₹2,00,000.00.'), findsOneWidget);
  });

  testWidgets('What only the gateway can know is said just the same', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    gateway.moveElsewhere(-9500, description: 'Somewhere else');

    await tap(tester, 'Pay a test shop');
    await tap(tester, 'Pay ₹20.00');

    expect(find.text('You have ₹5.00. Enter that or less.'), findsOneWidget);
    expect(usable(tester, 'Pay ₹20.00'), isTrue, reason: 'it was refused, so another amount can be tried');
    expect(gateway.maya.balance.toGateway(), '5.00');
  });

  testWidgets('If the answer to a payment is lost, it can only be tried again, and is made once', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Pay a test shop');
    gateway.loseNextAnswer = true;
    await tap(tester, 'Pay ₹20.00');

    expect(find.textContaining('it cannot be done twice'), findsOneWidget);
    expect(tester.widget<TextField>(find.byType(TextField)).enabled, isFalse);
    await tester.tap(find.text('Meera’s Thali House'), warnIfMissed: false);
    await tester.pumpAndSettle();
    expect(tester.widget<TextField>(find.byType(TextField)).controller!.text, '20');
    await tap(tester, 'Try again');

    expect(find.text('Paid ₹20.00 to Asha’s Tea Stall.'), findsOneWidget);
    expect(find.text('₹80.00'), findsOneWidget);
    expect(find.text('−₹20.00'), findsOneWidget);
    expect(gateway.maya.balance.toGateway(), '80.00');
  });

  for (final (code, status, said) in const [
    ('TOO_MANY_REQUESTS', 429, 'That was a lot in a short time. Wait a minute, then try again.'),
    ('WALLET_BUSY', 503, 'The wallet is busy. Try again in a moment.'),
  ]) {
    testWidgets('A second try that is refused with $code leaves the first one open', (tester) async {
      await show(tester);
      await open(tester);
      await add(tester, '100');
      await tap(tester, 'Pay a test shop');
      gateway.loseNextAnswer = true;
      await tap(tester, 'Pay ₹20.00');

      gateway.answerOnceWith = PretendGateway.refusal(code, status);
      await tap(tester, 'Try again');
      expect(find.text(said), findsOneWidget);
      expect(find.textContaining('it cannot be done twice'), findsOneWidget);
      expect(tester.widget<TextField>(find.byType(TextField)).enabled, isFalse);

      final held = gateway.holdNextAnswer = Completer<void>();
      await tap(tester, 'Try again');
      expect(find.text(said), findsNothing, reason: 'that was about the try before');
      held.complete();
      await tester.pumpAndSettle();
      expect(find.text('Paid ₹20.00 to Asha’s Tea Stall.'), findsOneWidget);
      expect(gateway.maya.balance.toGateway(), '80.00', reason: 'it was paid once');
    });
  }

  testWidgets('If the first try did not arrive and there is too little money now, another amount can be paid', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Pay a test shop');
    gateway.offline = true;
    await tap(tester, 'Pay ₹20.00');
    expect(find.textContaining('it cannot be done twice'), findsOneWidget);

    gateway
      ..offline = false
      ..moveElsewhere(-9500, description: 'Somewhere else');
    await tap(tester, 'Try again');
    expect(find.text('You have ₹5.00. Enter that or less.'), findsOneWidget);
    expect(find.textContaining('it cannot be done twice'), findsNothing);
    await tester.enterText(find.byType(TextField), '3');
    await tester.pumpAndSettle();
    await tap(tester, 'Pay ₹3.00');

    expect(find.text('Paid ₹3.00 to Asha’s Tea Stall.'), findsOneWidget);
    expect(gateway.maya.balance.toGateway(), '2.00');
  });

  for (final (what, stop, said) in <(String, void Function(KeptWallet), String)>[
    ('staff froze the wallet', (maya) => maya.frozenByUsAt = DateTime(2026, 12, 28, 21), 'We froze this wallet today.'),
    ('the visa ended', (maya) => maya.status = 'VisaOver', 'Your visa has ended, so no money can go in or out.'),
    ('staff no longer accept the papers', (maya) => maya.status = 'NotAccepted', 'We could not accept your passport ending in 0001'),
  ]) {
    testWidgets('If $what meanwhile, the sheet closes and the page says so', (tester) async {
      await show(tester);
      await open(tester);
      await add(tester, '100');
      await tester.pumpAndSettle(const Duration(seconds: 5)); // the message at the foot is gone
      await tap(tester, 'Pay a test shop');
      stop(gateway.maya);
      await tap(tester, 'Pay ₹20.00');

      expect(find.byType(TextField), findsNothing);
      expect(find.textContaining(said), findsOneWidget);
      expect(find.byType(SnackBar), findsNothing, reason: 'nothing was paid');
      expect(find.text('₹100.00'), findsOneWidget);
    });
  }

  testWidgets('If the wallet was frozen after a payment that got no answer, the page shows both', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Pay a test shop');
    gateway.loseNextAnswer = true;
    await tap(tester, 'Pay ₹20.00');
    gateway.maya.frozenByUsAt = DateTime(2026, 12, 28, 21);
    await tap(tester, 'Close');

    expect(find.textContaining('We froze this wallet today.'), findsOneWidget);
    expect(find.text('₹80.00'), findsOneWidget);
    expect(find.text('−₹20.00'), findsOneWidget);
  });

  testWidgets('Whoever closes the sheet instead sees what became of it', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Pay a test shop');
    gateway.loseNextAnswer = true;
    await tap(tester, 'Pay ₹20.00');
    await tap(tester, 'Close');

    expect(find.text('₹80.00'), findsOneWidget);
    expect(find.text('−₹20.00'), findsOneWidget);
  });

  testWidgets('If that cannot be seen either, nobody can pay again before it can', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Pay a test shop');
    gateway
      ..loseNextAnswer = true
      ..answersLeft = 1;
    await tap(tester, 'Pay ₹20.00');
    await tap(tester, 'Close');

    expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);
    expect(find.text('₹100.00'), findsOneWidget, reason: 'the payment is made and not seen yet');
    expect([usable(tester, 'Pay a test shop'), usable(tester, 'Add test money')], [false, false]);

    gateway
      ..answersLeft = null
      ..offline = false;
    await tap(tester, 'Try again');
    expect(find.text('₹80.00'), findsOneWidget);
    expect([usable(tester, 'Pay a test shop'), usable(tester, 'Add test money')], [true, true]);
  });

  testWidgets('A sheet closed before the answer came leaves the payment to be looked for', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Pay a test shop');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Pay ₹20.00');
    expect(usable(tester, 'Paying…'), isFalse);
    await tap(tester, 'Close');

    expect(find.byType(TextField), findsNothing);
    expect([usable(tester, 'Checking your wallet…'), usable(tester, 'Add test money')], [false, false]);
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('₹80.00'), findsOneWidget);
    expect([usable(tester, 'Pay a test shop'), usable(tester, 'Add test money')], [true, true]);
  });

  testWidgets('A screen reader says it by itself when it is not clear whether it was done', (tester) async {
    final handle = tester.ensureSemantics();
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tester.pumpAndSettle(const Duration(seconds: 5)); // the message at the foot is gone
    await tap(tester, 'Pay a test shop');
    expect(readOut(), isEmpty);
    gateway.loseNextAnswer = true;

    await tap(tester, 'Pay ₹20.00');

    expect(readOut(), ['No answer came, so it is not clear yet whether this was done. Try again: it cannot be done twice.']);
    handle.dispose();
  });
}
