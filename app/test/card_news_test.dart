import 'dart:async';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';

import 'on_screen.dart';
import 'pretend_cards.dart';
import 'pretend_gateway.dart';

/// Money that is on its way between a wallet and a card: the page for it, and what the wallet says about it.
void main() {
  setUp(() => gateway = PretendGateway());

  /// Maya adds ₹5,000 with this card, as far as it gets without anybody doing anything else.
  Future<void> addWith(WidgetTester tester, String card) async {
    await askWhatItCosts(tester, '5000');
    await enterCard(tester, card);
    await tap(tester, 'Pay USD 61.01');
  }

  Future<void> begin(WidgetTester tester, {Size size = phone}) async {
    await show(tester, size: size);
    await open(tester);
  }

  testWidgets('Money that takes a while is looked for with a button, until it is there', (tester) async {
    final handle = tester.ensureSemantics();
    gateway.cards.slow = true;
    await begin(tester);
    await addWith(tester, british);
    expect(find.text('₹5,000.00 is on its way'), findsOneWidget);
    expect(find.text('Your Visa ending in 0000 pays USD 61.01 for it. That can take a few minutes.'), findsOneWidget);

    await tap(tester, 'Check again');
    expect(readOut(), ['Nothing has changed yet.']);
    gateway.cards.arrive(gateway.maya);
    gateway.asked.clear();
    final held = gateway.holdNextAnswer = Completer<void>();
    await tester.tap(find.text('Check again'));
    await tester.tap(find.text('Check again')); // before the button can show that it was pressed
    await tester.pumpAndSettle();
    expect(usable(tester, 'One moment…'), isFalse);
    expect(readOut(), isEmpty, reason: 'that was about the time before');
    held.complete();
    await tester.pumpAndSettle();

    expect(find.text('Added ₹5,000.00.'), findsOneWidget);
    expect(find.text('+₹5,000.00'), findsOneWidget);
    expect(gateway.asksFor('GET', '/v1/wallet/top-ups/${gateway.maya.topUps.single.id}'), hasLength(1));
    handle.dispose();
  });

  testWidgets('If nobody answers, that is said and it can be tried again', (tester) async {
    gateway.cards.slow = true;
    await begin(tester);
    await addWith(tester, british);
    gateway.offline = true;
    await tap(tester, 'Check again');

    expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);
    gateway.offline = false;
    await tap(tester, 'Check again');
    expect(find.text('No answer came. Check your connection, then try again.'), findsNothing);
    expect(find.text('Nothing has changed yet.'), findsOneWidget);
  });

  testWidgets('Whoever leaves without an answer sees in their wallet what became of it', (tester) async {
    gateway.cards.slow = true;
    await begin(tester);
    await addWith(tester, british);
    gateway.cards.arrive(gateway.maya);
    gateway.loseNextAnswer = true;
    await tap(tester, 'Check again');
    await tap(tester, 'Back to my wallet');

    expect(find.text('+₹5,000.00'), findsOneWidget);
    expect(find.text('₹5,000.00 is on its way'), findsNothing);
  });

  testWidgets('How far it has got can be looked up although the wallet is frozen', (tester) async {
    gateway.cards.slow = true;
    await begin(tester);
    await addWith(tester, british);
    gateway.maya.frozenByUsAt = DateTime(2026, 12, 28, 21);
    await comeBack(tester);

    await tap(tester, 'Check again');
    expect(find.text('Nothing has changed yet.'), findsOneWidget);
    expect(usable(tester, 'Check again'), isTrue);
  });

  testWidgets('It is said in the wallet as well, and does not have to be waited for', (tester) async {
    gateway.cards.slow = true;
    await begin(tester);
    await addWith(tester, british);
    await tap(tester, 'Back to my wallet');

    expect(find.text('₹5,000.00 is on its way'), findsOneWidget);
    expect(find.text('Hide this'), findsNothing, reason: 'something is still to come');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Check again');
    expect(usable(tester, 'Checking…'), isFalse);
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('₹5,000.00 is on its way'), findsOneWidget);
    gateway.cards.arrive(gateway.maya);
    await tap(tester, 'Check again');
    expect(find.text('₹5,000.00 is on its way'), findsNothing);
    expect(find.text('Check again'), findsNothing);
    expect(find.text('+₹5,000.00'), findsOneWidget);
  });

  testWidgets('A second card has to wait until the first has paid', (tester) async {
    gateway.cards.slow = true;
    await begin(tester);
    await addWith(tester, british);
    await tap(tester, 'Back to my wallet');
    await addWith(tester, american);

    expect(find.text('What you added last is still on its way. Try again in a few minutes.'), findsOneWidget);
    expect(find.text('Your card pays'), findsOneWidget);
  });

  testWidgets('What came to nothing is said in the wallet until somebody hides it', (tester) async {
    await begin(tester);
    await addWith(tester, poor);
    await tap(tester, 'Back to my wallet');
    // The bank is told the code somewhere else.
    gateway.maya.topUps.single.end('INSUFFICIENT_FUNDS', 'There is not enough money on this card. Nothing was taken from your card.');
    await comeBack(tester);

    expect(find.text('₹5,000.00 was not added'), findsOneWidget);
    expect(find.text('There is not enough money on this card. Nothing was taken from your card.'), findsOneWidget);
    expect(find.text('Check again'), findsNothing, reason: 'nothing more happens');
    await tap(tester, 'Hide this');
    expect(find.text('₹5,000.00 was not added'), findsNothing);
    await comeBack(tester);
    expect(find.text('₹5,000.00 was not added'), findsNothing);
  });

  testWidgets('Whoever comes back with the keyboard does not hide what they have not read', (tester) async {
    await begin(tester, size: computer);
    await addWith(tester, poor);
    await tap(tester, 'Back to my wallet');
    await tabTo(tester, 'Enter the code');
    await press(tester, LogicalKeyboardKey.enter);
    gateway.maya.topUps.single.end('TIMED_OUT', 'No answer came in time. Nothing was taken from your card.');
    await tabTo(tester, 'Back to my wallet');
    await press(tester, LogicalKeyboardKey.enter);
    await comeBack(tester);

    expect([find.text('Enter the code').evaluate().length, find.text('Hide this').evaluate().length], [0, 1]);
    expect(atTheKeyboard(tester), isNull, reason: 'the button that led to the page is gone');
    await press(tester, LogicalKeyboardKey.enter);
    expect(find.text('Hide this'), findsOneWidget);
  });

  testWidgets('Whoever looks again with the keyboard is still at that button afterwards, and at no other meanwhile', (tester) async {
    gateway.cards.slow = true;
    await begin(tester, size: computer);
    await addWith(tester, british);
    await tap(tester, 'Back to my wallet');
    await tabTo(tester, 'Check again');

    var held = gateway.holdNextAnswer = Completer<void>();
    await press(tester, LogicalKeyboardKey.enter);
    expect([usable(tester, 'Checking…'), atTheKeyboard(tester)], [false, null]);
    await press(tester, LogicalKeyboardKey.enter);
    expect(find.text('Checking…'), findsOneWidget, reason: 'the button before it signs out');
    held.complete();
    await tester.pumpAndSettle();
    expect(atTheKeyboard(tester), 'Check again');

    held = gateway.holdNextAnswer = Completer<void>();
    await press(tester, LogicalKeyboardKey.enter);
    await tabTo(tester, 'Add money');
    held.complete();
    await tester.pumpAndSettle();
    expect([find.text('Check again').evaluate().length, atTheKeyboard(tester)], [1, 'Add money'], reason: 'they have gone on');
  });

  testWidgets('Money that a card gets back is said, until it is back', (tester) async {
    await begin(tester);
    await addWith(tester, german);
    await tap(tester, 'Back to my wallet');
    gateway.maya.topUps.single
      ..end('WALLET_FROZEN', 'Your wallet was frozen in the meantime. All of the money goes back to your card.')
      ..status = 'Returning';
    await comeBack(tester);

    expect(find.text('₹5,000.00 was not added'), findsOneWidget);
    expect(find.text('Your wallet was frozen in the meantime. All of the money goes back to your card.'), findsOneWidget);
    expect(find.text('Hide this'), findsNothing);
    gateway.cards.arrive(gateway.maya);
    await tap(tester, 'Check again');
    expect([find.text('Check again').evaluate().length, find.text('Hide this').evaluate().length], [0, 1]);
  });

  testWidgets('What goes back to a card and is not there yet is said', (tester) async {
    await begin(tester);
    await addWith(tester, british);
    gateway.cards.slow = true;
    await tap(tester, 'Send back what is left');
    await tap(tester, 'Send ₹5,000.00 back');

    expect(find.text('₹5,000.00 is on its way back.'), findsOneWidget);
    expect(find.text('USD 58.41 is on its way back'), findsOneWidget);
    expect(find.text('Visa ending in 0000 gets it for ₹5,000.00 from your wallet. That can take a few minutes.'), findsOneWidget);
    expect(find.text('−₹5,000.00'), findsOneWidget);
    await tester.pumpAndSettle(const Duration(seconds: 5)); // the message at the foot is gone
    gateway.cards.arrive(gateway.maya);
    await tap(tester, 'Check again');
    expect(find.textContaining('is on its way back'), findsNothing);
  });

  testWidgets('A wallet with nothing under way says nothing about cards', (tester) async {
    await begin(tester);
    await add(tester, 5000);

    expect(find.byWidgetPredicate((widget) => widget is Text && RegExp('way|added|bank').hasMatch(widget.data ?? '')), findsNothing);
    expect(find.text('Check again'), findsNothing);
  });
}
