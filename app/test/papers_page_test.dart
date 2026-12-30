import 'dart:async';

import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';

import 'on_screen.dart';
import 'pretend_gateway.dart';

/// Entering a passport and a visa.
void main() {
  setUp(
    () => gateway = PretendGateway()
      ..maya.status = 'NoPapers'
      ..maya.name = null
      ..maya.visaUntil = null,
  );

  String typed(WidgetTester tester, String label) => tester.widget<TextField>(find.widgetWithText(TextField, label)).controller!.text;

  Future<void> goThere(WidgetTester tester, {Size size = phone}) async {
    await show(tester, size: size);
    await open(tester);
    await tap(tester, 'Enter passport and visa');
  }

  Future<void> enterBoth(WidgetTester tester, String passport, String visa) async {
    await type(tester, 'Passport number', passport);
    await type(tester, 'Visa number', visa);
    await tap(tester, 'Send both numbers');
  }

  testWidgets('A passport and a visa are sent, and then staff have to see them', (tester) async {
    await goThere(tester);
    await enterBoth(tester, ' test 4567 1', 'Visa-00012');

    expect(find.byType(TextField), findsNothing);
    expect(
      find.text(
        'We have your passport ending in 5671 and your visa ending in 0012. Show both to our staff when you arrive in India. '
        'After that, money can go in and out.',
      ),
      findsOneWidget,
    );
    expect(jsonOf(gateway.asksFor('POST', '/v1/wallet/papers').single), {'passportNumber': 'TEST45671', 'visaNumber': 'VISA00012'});
  });

  testWidgets('It says what the numbers look like, and what happens after that', (tester) async {
    await goThere(tester);

    expect(
      find.text('We check both numbers now. When you arrive in India, show the papers to our staff, and money can go in and out.'),
      findsOneWidget,
    );
    for (final (label, looks) in [('Passport number', 'Made up: TEST and 5 digits.'), ('Visa number', 'Made up: VISA and 5 digits.')]) {
      expect(find.text(looks), findsOneWidget);
      final field = tester.widget<TextField>(find.widgetWithText(TextField, label));
      expect(field.textCapitalization, TextCapitalization.characters);
      expect([field.autocorrect, field.enableSuggestions], [false, false], reason: 'no keyboard learns the number of a passport');
    }
  });

  testWidgets('A real number is not sent anywhere', (tester) async {
    const wrongPassport = 'Enter TEST and 5 digits, such as TEST00001. Real passports are not taken.';
    const wrongVisa = 'Enter VISA and 5 digits, such as VISA00030. Real visas are not taken.';
    await goThere(tester);
    final asked = gateway.asked.length;
    await enterBoth(tester, 'K1234567', 'VJ1234567');
    expect([find.text(wrongPassport).evaluate().length, find.text(wrongVisa).evaluate().length], [1, 1]);

    await type(tester, 'Visa number', 'VISA00030');
    expect([find.text(wrongPassport).evaluate().length, find.text(wrongVisa).evaluate().length], [1, 0], reason: 'one was put right');
    await tap(tester, 'Send both numbers');
    expect(find.text(wrongPassport), findsOneWidget);
    await type(tester, 'Passport number', 'TEST00001');
    expect(find.text(wrongPassport), findsNothing);
    await type(tester, 'Visa number', '');
    await tap(tester, 'Send both numbers');
    expect([find.text(wrongPassport).evaluate().length, find.text(wrongVisa).evaluate().length], [0, 1]);
    expect(gateway.asked, hasLength(asked));
  });

  testWidgets('Both can be made up, and are then accepted', (tester) async {
    await goThere(tester);
    await enterBoth(tester, '', '');
    await tap(tester, 'Make both up for me');

    expect(typed(tester, 'Passport number'), matches(r'^TEST\d{4}1$'));
    expect(typed(tester, 'Visa number'), 'VISA00030');
    expect(find.textContaining('are not taken'), findsNothing);
    await tap(tester, 'Send both numbers');
    expect(find.textContaining('and your visa ending in 0030.'), findsOneWidget);
  });

  testWidgets('What the check says no to is said, and other numbers can be entered', (tester) async {
    final handle = tester.ensureSemantics();
    await goThere(tester);
    await enterBoth(tester, 'TEST00005', 'VISA00030');
    expect(find.text('Only somebody who is 18 or older can have a wallet.'), findsOneWidget);
    expect(readOut(), ['Only somebody who is 18 or older can have a wallet.']);
    expect(typed(tester, 'Passport number'), 'TEST00005');

    gateway.answerOnceWith = PretendGateway.refusal('PAPERS_CHECK_UNAVAILABLE', 503);
    await tap(tester, 'Send both numbers');
    expect(find.text('Only somebody who is 18 or older can have a wallet.'), findsNothing);
    expect(find.text('Papers cannot be checked just now, and nothing was kept. Try again later.'), findsOneWidget);

    await tap(tester, 'Make both up for me');
    expect(find.textContaining('Papers cannot be checked'), findsNothing);
    await type(tester, 'Visa number', 'VISA00012');
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pumpAndSettle();
    expect(find.textContaining('and your visa ending in 0012.'), findsOneWidget);
    handle.dispose();
  });

  testWidgets('While they are checked nothing can be changed, and two quick presses are one try', (tester) async {
    await goThere(tester);
    await tap(tester, 'Make both up for me');
    gateway.answerOnceWith = PretendGateway.refusal('PAPERS_CHECK_UNAVAILABLE', 503);
    await tap(tester, 'Send both numbers');
    expect(find.textContaining('Papers cannot be checked just now'), findsOneWidget);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tester.ensureVisible(find.text('Send both numbers'));
    await tester.tap(find.text('Send both numbers'));
    await tester.tap(find.text('Send both numbers'));
    await tester.pumpAndSettle();

    expect(find.textContaining('Papers cannot be checked just now'), findsNothing, reason: 'that was about the try before');
    expect([usable(tester, 'Checking…'), usable(tester, 'Make both up for me')], [false, false]);
    expect(tester.widgetList<TextField>(find.byType(TextField)).map((field) => field.enabled), [false, false]);
    held.complete();
    await tester.pumpAndSettle();
    expect(find.byType(TextField), findsNothing);
    expect(gateway.asksFor('POST', '/v1/wallet/papers'), hasLength(2));
  });

  testWidgets('If the answer is lost, the wallet knows whether they arrived', (tester) async {
    await goThere(tester);
    await tap(tester, 'Make both up for me');
    gateway.offline = true;
    await tap(tester, 'Send both numbers');
    expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);
    expect(find.byType(TextField), findsNWidgets(2), reason: 'they did not arrive');

    gateway
      ..offline = false
      ..loseNextAnswer = true;
    await tap(tester, 'Send both numbers');
    expect(find.byType(TextField), findsNothing, reason: 'they did');
    expect(find.textContaining('Show both to our staff'), findsOneWidget);
    expect(find.textContaining('No answer came.'), findsNothing);
  });

  testWidgets('Papers that somebody sent from elsewhere meanwhile will do', (tester) async {
    await goThere(tester);
    await tap(tester, 'Make both up for me');
    gateway.maya
      ..status = 'UnderReview'
      ..passport = 'XXXX7771';
    await tap(tester, 'Send both numbers');

    expect(find.byType(TextField), findsNothing);
    expect(find.textContaining('We have your passport ending in 7771'), findsOneWidget);
  });

  testWidgets('Whoever goes back while they are checked sees what came of it', (tester) async {
    await goThere(tester);
    await tap(tester, 'Make both up for me');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Send both numbers');
    await tap(tester, 'Back');
    expect(find.text('Enter passport and visa'), findsOneWidget);
    held.complete();
    await tester.pumpAndSettle();

    expect(find.textContaining('Show both to our staff'), findsOneWidget);
  });

  testWidgets('Whoever is signed out meanwhile is told so, and not that their papers are wrong', (tester) async {
    await goThere(tester);
    await tap(tester, 'Make both up for me');
    gateway.signEverybodyOut();
    await tap(tester, 'Send both numbers');

    expect(find.byType(TextField), findsNothing);
    expect(find.text('You were signed out'), findsOneWidget);
  });

  testWidgets('Which numbers lead where is said, for whoever tries them', (tester) async {
    await goThere(tester);

    final (lefts, heights) = (<double>{}, <double>{});
    for (final (ends, found) in [
      ('1 to 4', 'nothing'),
      ('5', 'somebody under 18'),
      ('6', 'somebody who holds a public office'),
      ('7', 'a passport that was reported lost'),
      ('8', 'somebody on a sanctions list'),
      ('9', 'no answer'),
      ('0', 'no such passport'),
    ]) {
      expect(find.bySemanticsLabel('$ends\n$found'), findsOneWidget, reason: 'A screen reader says it as one thing.');
      lefts.add(tester.getRect(find.text(found)).left);
      heights.add(tester.getRect(find.text(ends)).height);
    }
    expect(lefts, hasLength(1), reason: 'What is found stands in one column.');
    expect(heights, hasLength(1), reason: 'The digits fit in one line.');
    expect(find.textContaining('With 00 it ends today, and with 99 it ended yesterday.'), findsOneWidget);
  });

  testWidgets('No number is so long that it fits in no passport', (tester) async {
    await goThere(tester);
    await type(tester, 'Passport number', '1' * 100);
    expect(typed(tester, 'Passport number'), hasLength(30));
  });

  testWidgets('Enter leads from the passport to the visa, and then sends both', (tester) async {
    await goThere(tester);
    await type(tester, 'Passport number', 'TEST00001');
    await pressEnter(tester);
    expect(find.textContaining('Enter VISA and 5 digits'), findsNothing, reason: 'nobody was asked for the visa yet');
    tester.testTextInput.enterText('VISA00012');
    await pressEnter(tester);

    expect(find.textContaining('and your visa ending in 0012.'), findsOneWidget);
  });

  testWidgets('On a computer somebody can type at once, on a phone they see the page first', (tester) async {
    await goThere(tester);
    expect(tester.testTextInput.isVisible, isFalse);
    await tap(tester, 'Back');

    await goThere(tester, size: computer);
    tester.testTextInput.enterText('TEST');
    await tester.pumpAndSettle();
    expect(typed(tester, 'Passport number'), 'TEST');
  });
}
