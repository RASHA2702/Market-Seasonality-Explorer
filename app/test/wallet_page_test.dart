import 'dart:async';

import 'package:flutter/gestures.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';

import 'on_screen.dart';
import 'pretend_gateway.dart';

void main() {
  setUp(() => gateway = PretendGateway());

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

  testWidgets('While a wallet is being opened, nobody can open another', (tester) async {
    await show(tester);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Open a test wallet');

    expect(usable(tester, 'Opening…'), isFalse);
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('₹0.00'), findsOneWidget);
    expect(gateway.asksFor('POST', '/v1/sandbox/wallets'), hasLength(1));
  });

  testWidgets('On a computer the movements stand beside the balance, on a phone below it', (tester) async {
    Future<(Rect, Rect)> look(Size size) async {
      await show(tester, size: size);
      await tester.pumpAndSettle();
      return (tester.getRect(find.text('Add test money')), tester.getRect(find.text('Nothing in it yet')));
    }

    await show(tester);
    await open(tester);
    var (field, list) = await look(phone);
    expect(list.top, greaterThan(field.bottom));
    (field, list) = await look(computer);
    expect(list.left, greaterThan(field.right));
    expect(list.top, lessThan(field.top));
  });

  testWidgets('What a phone keeps for itself at the top is left free', (tester) async {
    tester.view.padding = const FakeViewPadding(top: 47);
    await show(tester);

    expect(tester.getRect(find.text('Test money only. Nothing here is real.')).top, greaterThan(47));
  });

  testWidgets('A long balance is as large as there is room for it', (tester) async {
    await show(tester, size: smallPhone, textScale: 2);
    await open(tester);
    await add(tester, '2,00,000');

    final balance = tester.getRect(find.text('₹2,00,000.00').first);
    expect(balance.left, greaterThanOrEqualTo(20));
    expect(balance.right, lessThanOrEqualTo(smallPhone.width - 20));
  });

  testWidgets('In the dark the app is dark', (tester) async {
    Brightness brightness() => Theme.of(tester.element(find.byType(Scaffold))).brightness;

    await show(tester);
    expect(brightness(), Brightness.light);
    await show(tester, brightness: Brightness.dark);
    await tester.pumpAndSettle();
    expect(brightness(), Brightness.dark);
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
    await comeBack(tester);
    expect(find.text('₹0.00'), findsOneWidget, reason: 'what was read last stays');
    gateway.offline = false;
    await tap(tester, 'Try again');
    expect(find.text('₹123.00'), findsOneWidget);
  });

  testWidgets('Coming back to the app reads the wallet again', (tester) async {
    await show(tester);
    await open(tester);
    gateway.moveElsewhere(12300);

    await comeBack(tester);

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
    expect(find.textContaining('That happens after 30 days'), findsOneWidget);
    expect(find.text('₹100.00'), findsNothing);
    await tap(tester, 'Open a new test wallet');
    expect(find.text('₹0.00'), findsOneWidget);
  });

  testWidgets('A wallet is closed only by somebody who means it', (tester) async {
    await show(tester);
    await open(tester);

    await tap(tester, 'Close this test wallet');
    await tap(tester, 'Keep it');
    await tap(tester, 'Close this test wallet');
    await tester.tapAt(const Offset(5, 5)); // beside the question
    await tester.pumpAndSettle();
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
    await comeBack(tester);

    List<String> said() => [
      for (final text in tester.widgetList<Text>(find.byType(Text)))
        if (text.data case final data? when RegExp(r'^(Today|Yesterday|\w+day .*|\+.*|\d\d:\d\d)$').hasMatch(data)) data,
    ];
    expect(said(), ['Today', '02:05', '+₹5.00', '01:05', '+₹4.00', 'Yesterday', '23:05', '+₹3.00']);

    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Show earlier movements');
    expect(usable(tester, 'Show earlier movements'), isFalse, reason: 'they are on their way');
    held.complete();
    await tester.pumpAndSettle();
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
    /// How strong the colour is that this movement stands on. Null if it is on nothing.
    double? mark(String amount) {
      final under = find.descendant(
        of: find.ancestor(of: find.text(amount), matching: find.byType(TweenAnimationBuilder<double>)),
        matching: find.byType(DecoratedBox),
      );
      return under.evaluate().isEmpty ? null : (tester.widget<DecoratedBox>(under.first).decoration as BoxDecoration).color!.a;
    }

    await show(tester);
    await open(tester);
    await add(tester, '100');
    await tap(tester, 'Add test money');
    await tester.enterText(find.byType(TextField), '200');
    await tester.testTextInput.receiveAction(TextInputAction.done);
    while (find.text('+₹200.00').evaluate().isEmpty) {
      await tester.pump(const Duration(milliseconds: 20));
    }
    expect([mark('+₹200.00'), mark('+₹100.00')], [greaterThan(0.3), isNull], reason: 'only what was just done');
    await tester.pumpAndSettle();
    expect(mark('+₹200.00'), 0);

    tester.platformDispatcher.accessibilityFeaturesTestValue = const FakeAccessibilityFeatures(disableAnimations: true);
    await tester.pumpAndSettle();
    expect(mark('+₹200.00'), isNull);
  });

  testWidgets('Only whoever uses the keyboard is shown where it is', (tester) async {
    bool ringed(String label) {
      final button = tester.widget<ButtonStyleButton>(find.ancestor(of: find.text(label), matching: find.bySubtype<ButtonStyleButton>()));
      final drawn = tester.widget<Material>(find.descendant(of: find.byWidget(button), matching: find.byType(Material)).first);
      return (drawn.shape! as OutlinedBorder).side.width == 3;
    }

    Future<void> press(LogicalKeyboardKey key) async {
      await tester.sendKeyEvent(key);
      await tester.pumpAndSettle();
    }

    const buttons = ['Pay a test shop', 'Add test money', 'Close this test wallet', 'Licences'];
    await show(tester);
    await open(tester);
    await add(tester, '100');
    expect(buttons.where(ringed), isEmpty);

    final seen = <String>[];
    for (final _ in buttons) {
      await press(LogicalKeyboardKey.tab);
      seen.addAll(buttons.where(ringed));
    }
    expect(seen, unorderedEquals(buttons), reason: 'each in its turn');
    expect(await tester.sendKeyEvent(LogicalKeyboardKey.f5), isFalse, reason: 'a key the app has no use for is left to the browser');

    for (final button in ['Pay a test shop', 'Add test money']) {
      while (!ringed(button)) {
        await press(LogicalKeyboardKey.tab);
      }
      await press(LogicalKeyboardKey.enter);
      await tester.tap(find.text('Close'), kind: PointerDeviceKind.mouse);
      await tester.pumpAndSettle();
      expect(buttons.where(ringed), isEmpty, reason: 'the keyboard is back at the button, and somebody uses the mouse now');
    }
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
            for (final text in find.byType(RichText).evaluate()) {
              final drawn = text.renderObject! as RenderParagraph;
              expect(drawn.didExceedMaxLines, isFalse, reason: 'cut off: ${drawn.text.toPlainText()}');
            }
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
          await enter(tester, '2,00,000.01');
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
    List<String> headings() => [
      for (final node in find.semantics.byFlag(SemanticsFlag.isHeader).evaluate())
        node.childrenCount == 0 ? node.label : '${node.label} with ${node.childrenCount} more things in it',
    ];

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

  testWidgets('A screen reader says it by itself when no answer comes', (tester) async {
    final handle = tester.ensureSemantics();
    gateway.offline = true;
    await show(tester);
    expect(readOut(), isEmpty);

    await open(tester);

    expect(readOut(), ['No answer came. Check your connection, then try again.']);
    handle.dispose();
  });
}
