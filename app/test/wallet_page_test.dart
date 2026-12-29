import 'dart:async';

import 'package:flutter/gestures.dart';
import 'package:flutter/semantics.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';
import 'package:wallet_app/main.dart';

import 'pretend_gateway.dart';

const phone = Size(390, 844);
const smallPhone = Size(320, 568);
const computer = Size(1280, 720);

void main() {
  late PretendGateway gateway;
  setUp(() => gateway = PretendGateway());

  /// Shows the app on a screen of this size, at twenty past nine in the evening wherever the test runs.
  Future<void> show(WidgetTester tester, {Size size = phone, double textScale = 1, Brightness brightness = Brightness.light}) async {
    tester.platformDispatcher
      ..textScaleFactorTestValue = textScale
      ..platformBrightnessTestValue = brightness
      ..alwaysUse24HourFormatTestValue = true;
    tester
        .view // last, because this is what makes the app look at all of it
      ..physicalSize = size
      ..devicePixelRatio = 1;
    addTearDown(tester.view.reset);
    addTearDown(tester.platformDispatcher.clearAllTestValues);
    gateway.now = DateTime(2026, 12, 28, 21, 15);
    await tester.pumpWidget(WalletApp(model: gateway.model, now: () => DateTime(2026, 12, 28, 21, 20)));
  }

  Future<void> tap(WidgetTester tester, String label) async {
    await tester.ensureVisible(find.text(label).last);
    await tester.pumpAndSettle();
    await tester.tap(find.text(label).last);
    await tester.pumpAndSettle();
  }

  Future<void> open(WidgetTester tester) => tap(tester, 'Open a test wallet');

  Future<void> add(WidgetTester tester, String amount) async {
    await tap(tester, 'Add test money');
    await tester.enterText(find.byType(TextField), amount);
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pumpAndSettle();
  }

  bool usable(WidgetTester tester, String label) =>
      tester.widget<ButtonStyleButton>(find.ancestor(of: find.text(label), matching: find.bySubtype<ButtonStyleButton>())).enabled;

  testWidgets('First there is a wallet to open, and what this is', (tester) async {
    await show(tester);

    expect(find.text('Test money only. Nothing here is real.'), findsOneWidget);
    expect(find.text('Rupees for your trip to India'), findsOneWidget);
    expect(find.text('Nobody asks for your name, a card or a passport.'), findsOneWidget);
    expect(gateway.asked, isEmpty);

    await open(tester);

    expect(find.text('₹0.00'), findsOneWidget);
    expect(find.text('Nothing in it yet'), findsOneWidget);
    expect(find.text('Add test money'), findsOneWidget);
    expect(find.text('Pay a test shop'), findsNothing, reason: 'there is nothing to pay with');
    expect(find.textContaining('This wallet belongs to Test visitor 0001.'), findsOneWidget);
    expect(find.text('Test money only. Nothing here is real.'), findsOneWidget);
  });

  testWidgets('Test money is added with a few taps, and then listed', (tester) async {
    await show(tester);
    await open(tester);

    await tap(tester, 'Add test money');
    expect(find.text('You can add ₹2,00,000.00 or less.'), findsOneWidget);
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
    await tap(tester, 'Close');
    await tap(tester, 'Add test money');
    await tester.enterText(find.byType(TextField), '1,99,900.01');
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pumpAndSettle();

    expect(find.text('This wallet may hold ₹2,00,000.00. Enter ₹1,99,900.00 or less.'), findsOneWidget);
    expect(gateway.asked, hasLength(asked));
  });

  testWidgets('What only the gateway can know is said just the same', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    gateway.moveElsewhere(-9500, description: 'Somewhere else');

    await tap(tester, 'Pay a test shop');
    await tap(tester, 'Pay ₹20.00');

    expect(find.textContaining('Enter that or less.'), findsOneWidget);
    expect(usable(tester, 'Pay ₹20.00'), isTrue, reason: 'it was refused, so another amount can be tried');
    expect(gateway.balance.toGateway(), '5.00');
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
    await tap(tester, 'Try again');

    expect(find.text('Paid ₹20.00 to Asha’s Tea Stall.'), findsOneWidget);
    expect(find.text('₹80.00'), findsOneWidget);
    expect(find.text('−₹20.00'), findsOneWidget);
    expect(gateway.balance.toGateway(), '80.00');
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
      await tap(tester, 'Try again');

      expect(find.text('Paid ₹20.00 to Asha’s Tea Stall.'), findsOneWidget);
      expect(gateway.balance.toGateway(), '80.00', reason: 'it was paid once');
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
    expect(find.textContaining('Enter that or less.'), findsOneWidget);
    expect(find.textContaining('it cannot be done twice'), findsNothing);
    await tester.enterText(find.byType(TextField), '3');
    await tester.pumpAndSettle();
    await tap(tester, 'Pay ₹3.00');

    expect(find.text('Paid ₹3.00 to Asha’s Tea Stall.'), findsOneWidget);
    expect(gateway.balance.toGateway(), '2.00');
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

  testWidgets('Without an answer the app says so and offers to try again', (tester) async {
    gateway.offline = true;
    await show(tester);
    await open(tester);

    expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);
    gateway.offline = false;
    await tap(tester, 'Try again');
    expect(find.text('₹0.00'), findsOneWidget);
    expect(find.text('No answer came. Check your connection, then try again.'), findsNothing);

    gateway.moveElsewhere(12300);
    gateway.offline = true;
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.inactive);
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
    await tester.pumpAndSettle();
    expect(find.text('₹0.00'), findsOneWidget, reason: 'what was read last stays');
    gateway.offline = false;
    await tap(tester, 'Try again');
    expect(find.text('₹123.00'), findsOneWidget);
  });

  testWidgets('Coming back to the app reads the wallet again', (tester) async {
    await show(tester);
    await open(tester);
    gateway.moveElsewhere(12300);

    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.inactive);
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
    await tester.pumpAndSettle();

    expect(find.text('₹123.00'), findsOneWidget);
  });

  testWidgets('A wallet that is over says why, also when it shows in the middle of a payment', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Pay a test shop');
    gateway.forgetEverybody();
    await tap(tester, 'Pay ₹20.00');

    expect(find.byType(TextField), findsNothing);
    expect(find.text('This test wallet is closed'), findsOneWidget);
    expect(find.text('₹100.00'), findsNothing);
    await tap(tester, 'Open a new test wallet');
    expect(find.text('₹0.00'), findsOneWidget);
  });

  testWidgets('A wallet is closed only by somebody who means it', (tester) async {
    await show(tester);
    await open(tester);

    await tap(tester, 'Close this test wallet');
    await tap(tester, 'Keep it');
    expect(find.text('₹0.00'), findsOneWidget);
    expect(gateway.asksFor('DELETE', '/v1/wallet/session'), isEmpty);

    await tap(tester, 'Close this test wallet');
    await tap(tester, 'Close wallet');
    expect(find.text('Rupees for your trip to India'), findsOneWidget);
    expect(gateway.asksFor('DELETE', '/v1/wallet/session'), hasLength(1));
  });

  testWidgets('Movements stand under their day, and earlier ones are a tap away', (tester) async {
    gateway = PretendGateway(pageSize: 3);
    await show(tester);
    await open(tester);
    for (final (day, hour, units) in [(3, 8, 100), (26, 9, 200), (27, 23, 300), (28, 1, 400), (28, 2, 500)]) {
      gateway.now = DateTime(2026, 12, day, hour, 5);
      gateway.moveElsewhere(units);
    }
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.inactive);
    tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
    await tester.pumpAndSettle();

    List<String> said() => [
      for (final text in tester.widgetList<Text>(find.byType(Text)))
        if (text.data case final data? when RegExp(r'^(Today|Yesterday|\w+day .*|\+.*|\d\d:\d\d)$').hasMatch(data)) data,
    ];
    expect(said(), ['Today', '02:05', '+₹5.00', '01:05', '+₹4.00', 'Yesterday', '23:05', '+₹3.00']);

    await tap(tester, 'Show earlier movements');
    expect(said().skip(8), ['Saturday 26 December', '09:05', '+₹2.00', 'Thursday 3 December', '08:05', '+₹1.00']);
    expect(find.text('Show earlier movements'), findsNothing);
  });

  testWidgets('A large balance is explained to whoever is used to other groups of digits', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, '99,999.99');
    expect(find.textContaining('is how India writes'), findsNothing);
    await add(tester, '50,000.01');

    expect(find.text('₹1,50,000.00'), findsOneWidget);
    expect(find.text('1,50,000 is how India writes 150,000.'), findsOneWidget);
  });

  testWidgets('What was just done is pointed out for a moment, unless the device asks for stillness', (tester) async {
    Finder marks() => find.descendant(of: find.byType(MergeSemantics).first, matching: find.byType(MergeSemantics));
    Finder pointedOut() => find.ancestor(of: find.text('+₹100.00'), matching: find.byType(TweenAnimationBuilder<double>));

    await show(tester);
    await open(tester);
    await add(tester, '100');
    expect(pointedOut(), findsOneWidget);
    expect(marks(), findsNothing);

    tester.platformDispatcher.accessibilityFeaturesTestValue = const FakeAccessibilityFeatures(disableAnimations: true);
    await tester.pumpAndSettle();
    expect(pointedOut(), findsNothing);
  });

  testWidgets('Only whoever uses the keyboard is shown where it is', (tester) async {
    bool ringed(String label) {
      final button = tester.widget<ButtonStyleButton>(find.ancestor(of: find.text(label), matching: find.bySubtype<ButtonStyleButton>()));
      final drawn = tester.widget<Material>(find.descendant(of: find.byWidget(button), matching: find.byType(Material)).first);
      return (drawn.shape! as OutlinedBorder).side.width == 3;
    }

    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tester.tap(find.text('Pay a test shop'), kind: PointerDeviceKind.mouse);
    await tester.pumpAndSettle();
    await tester.tap(find.text('Close'), kind: PointerDeviceKind.mouse);
    await tester.pumpAndSettle();
    expect([ringed('Pay a test shop'), ringed('Add test money')], [false, false]);

    final seen = <String>{};
    for (var i = 0; i < 6; i++) {
      await tester.sendKeyEvent(LogicalKeyboardKey.tab);
      await tester.pumpAndSettle();
      seen.addAll(['Pay a test shop', 'Add test money', 'Close this test wallet', 'Licences'].where(ringed));
    }
    expect(seen, ['Pay a test shop', 'Add test money', 'Close this test wallet', 'Licences'], reason: 'each in its turn');
  });

  testWidgets('The licences of what the app is made of can be read', (tester) async {
    await show(tester);
    await open(tester);

    await tap(tester, 'Licences');

    expect(find.byType(LicensePage), findsOneWidget);
  });

  group('Everything fits and can be read', () {
    for (final (name, size, scale) in [
      ('on a phone', phone, 1.0),
      ('on the smallest phone', smallPhone, 1.0),
      ('on the smallest phone with letters twice as large', smallPhone, 2.0),
      ('on a computer', computer, 1.0),
      ('in a small window', const Size(840, 480), 1.3),
    ]) {
      for (final brightness in Brightness.values) {
        testWidgets('$name, ${brightness.name}', (tester) async {
          final handle = tester.ensureSemantics();
          Future<void> check() async {
            if (find.byType(TextField).evaluate().isEmpty) {
              // It takes the box of a text field for its letters; see the test of the colours for those.
              await expectLater(tester, meetsGuideline(textContrastGuideline));
            }
            await expectLater(tester, meetsGuideline(androidTapTargetGuideline));
            await expectLater(tester, meetsGuideline(iOSTapTargetGuideline));
            await expectLater(tester, meetsGuideline(labeledTapTargetGuideline));
          }

          await show(tester, size: size, textScale: scale, brightness: brightness);
          await check();
          await open(tester);
          await check();
          await add(tester, '2,00,000');
          await tester.pumpAndSettle(const Duration(seconds: 5)); // the message at the foot is gone
          await check();
          await tap(tester, 'Pay a test shop');
          await check();
          await tap(tester, 'Blue Door Guest House');
          await tester.enterText(find.byType(TextField), '2,00,000.01');
          await tester.testTextInput.receiveAction(TextInputAction.done);
          await tester.pumpAndSettle();
          await check();
          await tap(tester, 'Close');
          await tap(tester, 'Close this test wallet');
          await check();
          handle.dispose();
        });
      }
    }
  });

  testWidgets('A screen reader hears what a movement was, and its headings', (tester) async {
    final handle = tester.ensureSemantics();
    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Pay a test shop');
    await tap(tester, 'Pay ₹20.00');

    expect(find.semantics.byLabel(RegExp(r'^Asha’s Tea Stall\n21:15\npaid ₹20\.00$')), findsOne);
    expect(find.semantics.byLabel(RegExp(r'^Test money\n21:15\nadded ₹100\.00$')), findsOne);
    handle.dispose();
  });

  testWidgets('A screen reader can jump from heading to heading, and each is only itself', (tester) async {
    final handle = tester.ensureSemantics();
    List<String> headings() => [for (final node in find.semantics.byFlag(SemanticsFlag.isHeader).evaluate()) node.label];

    await show(tester);
    expect(headings(), ['Rupees for your trip to India', 'This is a trial']);
    await open(tester);
    expect(headings(), ['In your wallet\n₹0.00', 'Nothing in it yet']);
    await tap(tester, 'Add test money');
    expect(headings(), ['Add test money']);
    await tap(tester, '₹500');
    await tap(tester, 'Add ₹500.00');
    expect(headings(), ['In your wallet\n₹500.00', 'Today']);
    await tap(tester, 'Pay a test shop');
    expect(headings(), ['Pay a test shop']);
    await tap(tester, 'Close');
    gateway.forgetEverybody();
    await tap(tester, 'Pay a test shop');
    await tap(tester, 'Pay ₹20.00');
    expect(headings(), ['This test wallet is closed', 'This is a trial']);
    handle.dispose();
  });
}
