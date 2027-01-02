import 'dart:convert';

import 'package:flutter/semantics.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:material_ui/material_ui.dart';
import 'package:wallet_app/main.dart';

import 'pretend_gateway.dart';

const phone = Size(390, 844);
const smallPhone = Size(320, 568);
const computer = Size(1280, 720);

/// What the app on the screen asks. Each test starts with a new one.
late PretendGateway gateway;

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

/// Maya signs in, without going through the pages for it.
Future<void> open(WidgetTester tester) async {
  await gateway.letMayaIn();
  await tester.pumpAndSettle();
}

/// Types into the field that is called this.
Future<void> type(WidgetTester tester, String label, String text) async {
  await tester.enterText(find.widgetWithText(TextField, label), text);
  await tester.pumpAndSettle();
}

/// What stands in the field that is called this.
String typed(WidgetTester tester, String label) => tester.widget<TextField>(find.widgetWithText(TextField, label)).controller!.text;

/// Presses Enter in the field that somebody types in. What that does is up to the field.
Future<void> pressEnter(WidgetTester tester) async {
  final does = tester.testTextInput.setClientArgs!['inputAction'];
  await tester.testTextInput.receiveAction(TextInputAction.values.firstWhere((action) => '$action' == does));
  await tester.pumpAndSettle();
}

Future<void> press(WidgetTester tester, LogicalKeyboardKey key) async {
  await tester.sendKeyEvent(key);
  await tester.pumpAndSettle();
}

/// What is written on the button that Enter would press. Null if the keyboard is at none.
String? atTheKeyboard(WidgetTester tester) {
  final at = primaryFocus!;
  if (at is FocusScopeNode) {
    return null; // somewhere on the page
  }
  final words = find.descendant(of: find.byElementPredicate((element) => element == at.context), matching: find.byType(Text));
  return tester.widgetList<Text>(words).singleOrNull?.data; // none in a field
}

/// Goes on with the Tab key until the keyboard is at this button.
Future<void> tabTo(WidgetTester tester, String label) async {
  for (var i = 0; i < 40; i++) {
    await press(tester, LogicalKeyboardKey.tab);
    if (atTheKeyboard(tester) == label) {
      return;
    }
  }
  fail('The Tab key does not get to “$label”.');
}

/// Enters an amount where one is asked for, and presses the key for done.
Future<void> enter(WidgetTester tester, String amount) async {
  await tester.enterText(find.byType(TextField), amount);
  await tester.testTextInput.receiveAction(TextInputAction.done);
  await tester.pumpAndSettle();
}

/// Maya gets this many rupees in another way than here, and looks at the app again.
Future<void> add(WidgetTester tester, int rupees) async {
  gateway.moveElsewhere(rupees * 100);
  await comeBack(tester);
}

/// Goes from the wallet to where the card is asked for that pays this amount.
Future<void> askWhatItCosts(WidgetTester tester, String amount, {String currency = 'US dollars'}) async {
  await tap(tester, 'Add money');
  await type(tester, 'Amount', amount);
  await tap(tester, currency);
  await tap(tester, 'See what it costs');
}

/// Fills a card in by hand.
Future<void> enterCard(WidgetTester tester, String number, {String expiry = '1229', String securityCode = '123'}) async {
  await type(tester, 'Card number', number);
  await type(tester, 'Expiry date', expiry);
  await type(tester, 'Security code', securityCode);
}

/// As when somebody looks at something else and then at the app again.
Future<void> comeBack(WidgetTester tester) async {
  tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.inactive);
  tester.binding.handleAppLifecycleStateChanged(AppLifecycleState.resumed);
  await tester.pumpAndSettle();
}

/// Whether this is a button with a face: what most people are here for.
bool standsOut(String label) => find.ancestor(of: find.text(label), matching: find.byType(FilledButton)).evaluate().isNotEmpty;

bool usable(WidgetTester tester, String label) =>
    tester.widget<ButtonStyleButton>(find.ancestor(of: find.text(label), matching: find.bySubtype<ButtonStyleButton>())).enabled;

/// What a screen reader says without being asked, when it comes up. The tester has to ensure semantics first.
List<String> readOut() => [for (final node in find.semantics.byFlag(SemanticsFlag.isLiveRegion).evaluate()) node.label];

/// What a screen reader can jump to, one after the other, as [readOut] has it.
List<String> headings() => [
  for (final node in find.semantics.byFlag(SemanticsFlag.isHeader).evaluate())
    node.childrenCount == 0 ? node.label : '${node.label} with ${node.childrenCount} more things in it',
];

/// What was sent with a request.
Map<String, Object?> jsonOf(http.Request request) => jsonDecode(request.body) as Map<String, Object?>;
