import 'dart:async';

import 'package:flutter/gestures.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';

import 'on_screen.dart';
import 'pretend_cards.dart';
import 'pretend_gateway.dart';

void main() {
  setUp(() => gateway = PretendGateway());

  testWidgets('First there are the ways in, and what this is', (tester) async {
    await show(tester);

    expect(find.text('Test money only. Nothing here is real.'), findsOneWidget);
    expect(find.text('Rupees for your trip to India'), findsOneWidget);
    expect(find.text('Sign up as somebody you make up, add money with a test card and pay test shops with it.'), findsOneWidget);
    expect(find.text('The money is made up, and so are the cards and the shops.'), findsOneWidget);
    expect(find.text('Make up the address and the passport too. Real ones are not taken.'), findsOneWidget);
    expect(find.text('Closing the app signs you out. Your wallet stays, and you can sign in to it again.'), findsOneWidget);
    expect([standsOut('Sign up'), standsOut('Sign in')], [true, false]);
    expect(
      [
        for (final label in ['Sign up', 'Sign in', 'Freeze my wallet']) tester.getTopLeft(find.text(label)).dy,
      ],
      isSorted,
      reason: 'whoever is new comes first',
    );
    expect(gateway.asked, isEmpty);

    await open(tester);

    expect(find.text('₹0.00'), findsOneWidget);
    expect(find.text('Nothing in it yet'), findsOneWidget);
    expect(standsOut('Add money'), isTrue);
    expect(find.text('Pay a test shop'), findsNothing, reason: 'there is nothing to pay with');
    expect(find.text('Send back what is left'), findsNothing, reason: 'nothing is');
    expect(find.text('This is the wallet of Anna Testperson. You are signed in as maya@example.com.'), findsOneWidget);
    expect(
      find.text(
        'Your visa ends on Wednesday 27 January 2027. Until then you can add money and pay. What is left can go back to your card after '
        'that too.',
      ),
      findsOneWidget,
    );
    expect(find.text('Test money only. Nothing here is real.'), findsOneWidget);
  });

  testWidgets('With money in it, it is for paying first', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, 100);

    expect([standsOut('Pay a test shop'), standsOut('Add money'), standsOut('Send back what is left')], [true, false, false]);
    expect([
      for (final label in ['Pay a test shop', 'Add money', 'Send back what is left']) tester.getTopLeft(find.text(label)).dy,
    ], isSorted);
  });

  testWidgets('Before the gateway has said how much can be added, nobody is asked how much', (tester) async {
    gateway.moveElsewhere(50000);
    await show(tester);
    final sent = await gateway.model.signIn(gateway.maya.email, gateway.maya.password);
    gateway.answersLeft = 1;
    await gateway.model.enterCode(sent, gateway.code);
    await tester.pumpAndSettle();
    expect([usable(tester, 'Pay a test shop'), usable(tester, 'Add money')], [true, false]);

    gateway
      ..answersLeft = null
      ..offline = false;
    await tap(tester, 'Try again');

    expect(usable(tester, 'Add money'), isTrue);
  });

  group('Money cannot go in or out', () {
    /// Shows Maya's wallet as it is after [change]. [goesBack] says whether what is in it can still go back to her card.
    Future<void> stand(WidgetTester tester, void Function(KeptWallet maya) change, {bool goesBack = true}) async {
      gateway.moveElsewhere(50000);
      change(gateway.maya);
      await show(tester);
      await open(tester);
      expect(find.text('₹500.00'), findsOneWidget);
      expect([find.text('Pay a test shop').evaluate(), find.text('Add money').evaluate()], [isEmpty, isEmpty]);
      expect(find.text('Send back what is left'), goesBack ? findsOneWidget : findsNothing);
      expect(find.textContaining('Your visa ends on'), findsNothing);
    }

    testWidgets('before a passport and a visa were entered', (tester) async {
      await stand(
        tester,
        (maya) => maya
          ..status = 'NoPapers'
          ..name = null,
      );

      expect(find.text('Money can go in and out once we know who you are.'), findsOneWidget);
      expect(find.text('You are signed in as maya@example.com.'), findsOneWidget);
      await tap(tester, 'Enter passport and visa');
      expect(find.text('Your passport and visa'), findsOneWidget);
    });

    testWidgets('while staff have not seen them, and it can be looked up whether they have', (tester) async {
      await stand(tester, (maya) => maya.status = 'UnderReview');

      expect(find.textContaining('We have your passport ending in 0001 and your visa ending in 0030.'), findsOneWidget);
      expect(find.textContaining('whoever runs the server plays them'), findsOneWidget);
      final held = gateway.holdNextAnswer = Completer<void>();
      await tap(tester, 'Check again');
      expect(usable(tester, 'Checking…'), isFalse);
      gateway.maya.status = 'Approved';
      held.complete();
      await tester.pumpAndSettle();
      await tap(tester, 'Check again');

      expect(find.text('Pay a test shop'), findsOneWidget);
      expect(find.textContaining('whoever runs the server plays them'), findsNothing);
    });

    testWidgets('when staff did not accept them', (tester) async {
      await stand(tester, (maya) => maya.status = 'NotAccepted');

      expect(
        find.text(
          'We could not accept your passport ending in 0001 and your visa ending in 0030. Enter them again, or speak to our staff.',
        ),
        findsOneWidget,
      );
      expect(usable(tester, 'Enter passport and visa'), isTrue);
    });

    testWidgets('when the visa has ended, other than back to the card: that is what most want then', (tester) async {
      await stand(tester, (maya) => maya.status = 'VisaOver');

      expect(
        find.text('Your visa has ended, so you can neither add money nor pay. Send back what is left, or enter your new visa to go on.'),
        findsOneWidget,
      );
      expect([standsOut('Send back what is left'), standsOut('Enter passport and visa')], [true, false]);
      await tap(tester, 'Enter passport and visa');
      expect(find.text('Your passport and visa'), findsOneWidget);
      await tap(tester, 'Back');
      await tap(tester, 'Send back what is left');
      expect(find.textContaining('It goes to the cards it came from'), findsOneWidget);
    });

    testWidgets('when the visa has ended and nothing is left, which leaves one thing to do', (tester) async {
      gateway.maya.status = 'VisaOver';
      await show(tester);
      await open(tester);

      expect(find.text('Your visa has ended. Enter your new one to go on.'), findsOneWidget);
      expect(standsOut('Enter passport and visa'), isTrue);
      expect(find.text('Send back what is left'), findsNothing);
    });

    testWidgets('while staff have frozen the wallet', (tester) async {
      await stand(tester, (maya) => maya.frozenByUsAt = DateTime(2026, 12, 27, 23, 59), goesBack: false);

      expect(find.text('We froze this wallet yesterday. No money can go in or out. Speak to our staff about it.'), findsOneWidget);
      expect(find.text('Unfreeze it'), findsNothing, reason: 'that is not for them to do');
      expect(find.text('Freeze this wallet'), findsOneWidget, reason: 'it stays frozen then, whatever staff do');
      gateway.maya.frozenByUsAt = null;
      await tap(tester, 'Check again');
      expect(find.text('Pay a test shop'), findsOneWidget);
    });

    testWidgets('while they have frozen it themselves, until they unfreeze it', (tester) async {
      await stand(tester, (maya) => maya.frozenByYouAt = DateTime(2026, 12, 28, 0, 1), goesBack: false);

      expect(find.text('You froze this wallet today. No money can go in or out.'), findsOneWidget);
      expect(find.text('Freeze this wallet'), findsNothing, reason: 'it is frozen');
      gateway.offline = true;
      await tap(tester, 'Unfreeze it');
      expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);
      gateway.offline = false;
      final held = gateway.holdNextAnswer = Completer<void>();
      await tap(tester, 'Unfreeze it');
      expect(usable(tester, 'One moment…'), isFalse);
      held.complete();
      await tester.pumpAndSettle();

      expect(find.text('Pay a test shop'), findsOneWidget);
      expect(find.text('No answer came. Check your connection, then try again.'), findsNothing);
      expect(gateway.maya.frozenByYouAt, isNull);
    });

    for (final (status, next) in [('UnderReview', 'Check again'), ('NotAccepted', 'Enter passport and visa')]) {
      testWidgets('and whoever unfreezes it with the keyboard is not at “$next” afterwards', (tester) async {
        await stand(tester, goesBack: false, (maya) {
          maya
            ..status = status
            ..frozenByYouAt = DateTime(2026, 12, 28, 0, 1);
        });

        await tabTo(tester, 'Unfreeze it');
        await press(tester, LogicalKeyboardKey.enter);

        expect(find.text(next), findsOneWidget);
        expect(atTheKeyboard(tester), isNull);
      });
    }
  });

  testWidgets('A wallet is frozen only by somebody who means it', (tester) async {
    await show(tester);
    await open(tester);

    await tap(tester, 'Freeze this wallet');
    expect(
      find.text('No money can go in or out, and everybody is signed out, here too. You can unfreeze it once you sign in again.'),
      findsOneWidget,
    );
    await tap(tester, 'Leave it open');
    await tap(tester, 'Freeze this wallet');
    await tester.tapAt(const Offset(5, 5)); // beside the question
    await tester.pumpAndSettle();
    expect(find.text('₹0.00'), findsOneWidget);
    expect(gateway.asksFor('POST', '/v1/wallet/freeze'), isEmpty);

    await tap(tester, 'Freeze this wallet');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Freeze it');
    expect(usable(tester, 'Freezing…'), isFalse);
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('Your wallet is frozen'), findsOneWidget);
    expect(find.text('No money can go in or out, and everybody was signed out. Sign in to unfreeze it.'), findsOneWidget);
    expect(find.byType(AlertDialog), findsNothing);
    expect(gateway.maya.frozenByYouAt, isNotNull);
  });

  testWidgets('Whoever closes the question while it freezes still sees that it did', (tester) async {
    await show(tester);
    await open(tester);
    await tap(tester, 'Freeze this wallet');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Freeze it');
    await tap(tester, 'Leave it open');
    expect(find.byType(AlertDialog), findsNothing);

    held.complete();
    await tester.pumpAndSettle();

    expect(find.text('Your wallet is frozen'), findsOneWidget);
  });

  testWidgets('A freeze that did not arrive is said where it was asked for, and can be tried again', (tester) async {
    final handle = tester.ensureSemantics();
    await show(tester);
    await open(tester);
    await tap(tester, 'Freeze this wallet');
    gateway.answerOnceWith = PretendGateway.refusal('WALLET_BUSY', 503);
    await tap(tester, 'Freeze it');

    const busy = 'The wallet is busy. Try again in a moment.';
    expect(find.descendant(of: find.byType(AlertDialog), matching: find.text(busy)), findsOneWidget);
    expect(readOut(), [busy]);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Freeze it');
    expect(find.text(busy), findsNothing, reason: 'that was about the try before');
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('Your wallet is frozen'), findsOneWidget);
    handle.dispose();
  });

  testWidgets('Whoever signs out is out at once, and sees what somebody new does', (tester) async {
    await show(tester);
    await open(tester);

    await tap(tester, 'Sign out');

    expect(find.text('Rupees for your trip to India'), findsOneWidget);
    expect(gateway.asksFor('DELETE', '/v1/wallet/session'), hasLength(1));
  });

  testWidgets('When nobody has touched the app for as long as the gateway says, whoever was signed in no longer is', (tester) async {
    gateway.idle = const Duration(minutes: 10);
    await show(tester);
    await tester.pump(const Duration(hours: 2));
    await open(tester);
    await tester.pump(const Duration(minutes: 9));
    await tap(tester, 'Freeze this wallet');
    await tester.pump(const Duration(minutes: 9));
    expect(find.text('Freeze this wallet?'), findsOneWidget);
    await tester.pump(const Duration(minutes: 1, seconds: 1));
    await tester.pumpAndSettle();

    expect(find.text('You were signed out'), findsOneWidget);
    expect(find.text('Freeze this wallet?'), findsNothing);
    expect(gateway.asksFor('DELETE', '/v1/wallet/session'), hasLength(1));
  });

  testWidgets('What is not read yet is not said to be nothing', (tester) async {
    gateway.moveElsewhere(50000);
    await show(tester);
    await tap(tester, 'Sign in');
    await type(tester, 'Email address', gateway.maya.email);
    await type(tester, 'Password', gateway.maya.password);
    await tap(tester, 'Send me a code');
    await type(tester, 'Code', gateway.code);
    gateway.answersLeft = 1;
    await tap(tester, 'Sign in');

    expect(find.text('₹500.00'), findsOneWidget);
    expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);
    expect(find.text('Nothing in it yet'), findsNothing);
    expect(find.text('Looking up where your money went…'), findsNothing, reason: 'nobody is looking just now');
    gateway
      ..answersLeft = null
      ..offline = false;
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Try again');
    expect(find.text('Looking up where your money went…'), findsOneWidget);
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('Looking up where your money went…'), findsNothing);
    expect(find.text('+₹500.00'), findsOneWidget);
  });

  testWidgets('On a computer the movements stand beside the balance, on a phone below it', (tester) async {
    Future<(Rect, Rect)> look(Size size) async {
      await show(tester, size: size);
      await tester.pumpAndSettle();
      return (tester.getRect(find.text('Add money')), tester.getRect(find.text('Nothing in it yet')));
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
    await add(tester, 200000);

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
    await show(tester);
    await open(tester);
    gateway
      ..moveElsewhere(12300)
      ..offline = true;
    await comeBack(tester);

    expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);
    expect(find.text('₹0.00'), findsOneWidget, reason: 'what was read last stays');
    gateway.offline = false;
    await tap(tester, 'Try again');
    expect(find.text('₹123.00'), findsOneWidget);
    expect(find.text('No answer came. Check your connection, then try again.'), findsNothing);
  });

  testWidgets('Coming back to the app reads the wallet again, and nobody has to wait for that', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, 100);
    gateway.moveElsewhere(12300);

    final held = gateway.holdNextAnswer = Completer<void>();
    await comeBack(tester);
    expect(find.text('₹100.00'), findsOneWidget);
    for (final label in ['Pay a test shop', 'Add money', 'Send back what is left']) {
      expect(usable(tester, label), isTrue, reason: label);
    }
    held.complete();
    await tester.pumpAndSettle();

    expect(find.text('₹223.00'), findsOneWidget);
  });

  testWidgets('Pulling the page down reads the wallet again, however little there is on it', (tester) async {
    await show(tester);
    await open(tester);
    gateway.moveElsewhere(12300);

    await tester.fling(find.text('₹0.00'), const Offset(0, 300), 1000);
    await tester.pumpAndSettle();

    expect(find.text('₹123.00'), findsOneWidget);
  });

  testWidgets('What happens to a wallet is nothing to a page that is gone', (tester) async {
    await show(tester);
    await tester.pumpWidget(const SizedBox());

    await open(tester);

    expect(gateway.model.wallet, isNotNull);
  });

  testWidgets('Whoever was signed out is told why, also in the middle of a payment', (tester) async {
    await show(tester);
    await open(tester);
    await add(tester, 100);
    await tap(tester, 'Pay a test shop');
    gateway.signEverybodyOut();
    await tap(tester, 'Pay ₹20.00');

    expect(find.byType(TextField), findsNothing);
    expect(find.text('You were signed out'), findsOneWidget);
    expect(find.textContaining('What is in your wallet is still there.'), findsOneWidget);
    expect(find.text('₹100.00'), findsNothing);
    expect([standsOut('Sign up'), standsOut('Sign in')], [false, true], reason: 'they have a wallet');
    expect(tester.getTopLeft(find.text('Sign in')).dy, lessThan(tester.getTopLeft(find.text('Sign up')).dy));
    expect(find.text('Freeze my wallet'), findsOneWidget);
    await open(tester);
    expect(find.text('₹100.00'), findsOneWidget);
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
    gateway.moveElsewhere(9999999);
    await comeBack(tester);
    expect(find.text('₹99,999.99'), findsOneWidget);
    expect(find.textContaining('is how India writes'), findsNothing);
    gateway.moveElsewhere(5000001);
    await comeBack(tester);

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
    await add(tester, 100);
    expect(mark('+₹100.00'), isNull, reason: 'it was not done here');
    await tap(tester, 'Pay a test shop');
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.tap(find.text('Pay ₹20.00'));
    for (var i = 0; i < 50 && find.text('−₹20.00').evaluate().isEmpty; i++) {
      await tester.pump(const Duration(milliseconds: 20));
    }
    expect([mark('−₹20.00'), mark('+₹100.00')], [greaterThan(0.3), isNull], reason: 'only what was just done');
    await tester.pumpAndSettle();
    expect(mark('−₹20.00'), 0);

    tester.platformDispatcher.accessibilityFeaturesTestValue = const FakeAccessibilityFeatures(disableAnimations: true);
    await tester.pumpAndSettle();
    expect(mark('−₹20.00'), isNull);
  });

  testWidgets('The Tab key goes through one half of a wide page after the other', (tester) async {
    await show(tester, size: computer);
    await open(tester);
    await add(tester, 100);
    const field = ['Pay a test shop', 'Add money', 'Send back what is left', 'Freeze this wallet', 'Sign out'];
    final isHigher = tester.getTopLeft(find.text('Licences')).dy < tester.getTopLeft(find.text(field.last)).dy;
    expect(isHigher, isTrue, reason: 'by height alone it would come before the last of them');

    final reached = <String?>[];
    for (final _ in [...field, 'Licences']) {
      await press(tester, LogicalKeyboardKey.tab);
      reached.add(atTheKeyboard(tester));
    }
    expect(reached, [...field, 'Licences']);
  });

  testWidgets('That is so as well when the second half was scrolled down', (tester) async {
    await show(tester, size: computer);
    await open(tester);
    await askWhatItCosts(tester, '5000');
    await enterCard(tester, german);
    await tap(tester, 'Pay USD 61.01');
    await tap(tester, 'Back to my wallet');
    for (var i = 0; i < 20; i++) {
      gateway.moveElsewhere(100);
    }
    await comeBack(tester);
    await tester.ensureVisible(find.text('Licences'));
    await tester.pumpAndSettle();
    expect(tester.getBottomLeft(find.text('Enter the code')).dy, lessThan(0));

    final reached = <String?>[];
    for (var i = 0; i < 7; i++) {
      await press(tester, LogicalKeyboardKey.tab);
      reached.add(atTheKeyboard(tester));
    }
    const field = ['Pay a test shop', 'Add money', 'Send back what is left', 'Freeze this wallet', 'Sign out'];
    expect(reached, [...field, 'Enter the code', 'Licences']);
  });

  testWidgets('Whoever pays all there is with the keyboard is not at “Add money” afterwards', (tester) async {
    await show(tester, size: computer);
    await open(tester);
    await add(tester, 20);
    await tabTo(tester, 'Pay a test shop');
    await press(tester, LogicalKeyboardKey.enter);
    await tabTo(tester, 'Pay ₹20.00');
    await press(tester, LogicalKeyboardKey.enter);

    expect([find.text('₹0.00').evaluate().length, find.text('Add money').evaluate().length], [1, 1]);
    expect(atTheKeyboard(tester), isNull, reason: 'the button that led to the payment is gone');
  });

  testWidgets('Only whoever uses the keyboard is shown where it is', (tester) async {
    bool ringed(String label) {
      final button = tester.widget<ButtonStyleButton>(find.ancestor(of: find.text(label), matching: find.bySubtype<ButtonStyleButton>()));
      final drawn = tester.widget<Material>(find.descendant(of: find.byWidget(button), matching: find.byType(Material)).first);
      return (drawn.shape! as OutlinedBorder).side.width == 3;
    }

    const buttons = ['Pay a test shop', 'Add money', 'Send back what is left', 'Freeze this wallet', 'Sign out', 'Licences'];
    await show(tester);
    await open(tester);
    await add(tester, 100);
    expect(buttons.where(ringed), isEmpty);

    final seen = <String>[];
    for (final _ in buttons) {
      await press(tester, LogicalKeyboardKey.tab);
      seen.addAll(buttons.where(ringed));
    }
    expect(seen, unorderedEquals(buttons), reason: 'each in its turn');
    expect(await tester.sendKeyEvent(LogicalKeyboardKey.f5), isFalse, reason: 'a key the app has no use for is left to the browser');

    for (final (button, back) in [('Pay a test shop', 'Close'), ('Add money', 'Back'), ('Send back what is left', 'Back')]) {
      await tabTo(tester, button);
      expect(ringed(button), isTrue);
      await press(tester, LogicalKeyboardKey.enter);
      await tester.tap(find.text(back), kind: PointerDeviceKind.mouse);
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
            // As wide as before, and tall enough that nothing is scrolled out of sight.
            tester.view.physicalSize = Size(size.width, 2400);
            await tester.pumpAndSettle();
            if (find.byType(TextField).evaluate().isEmpty) {
              // It takes the box of a text field for its letters; see the test of the colours for those.
              await expectLater(tester, meetsGuideline(textContrastGuideline));
            }
            await expectLater(tester, meetsGuideline(androidTapTargetGuideline));
            await expectLater(tester, meetsGuideline(iOSTapTargetGuideline));
            await expectLater(tester, meetsGuideline(labeledTapTargetGuideline));
            tester.view.physicalSize = size;
            await tester.pumpAndSettle();
          }

          await show(tester, size: size, textScale: scale, brightness: brightness);
          await check();
          await tap(tester, 'Sign up');
          await tap(tester, 'Send me a code'); // so that what is wrong is there as well
          await check();
          await type(tester, 'Email address', noor);
          await type(tester, 'Password', noorsPassword);
          await tap(tester, 'Send me a code');
          await type(tester, 'Code', '000000');
          await tap(tester, 'Open my wallet');
          await check();
          await type(tester, 'Code', gateway.code);
          await tap(tester, 'Open my wallet');
          await check();
          await tap(tester, 'Enter passport and visa');
          await tap(tester, 'Send both numbers');
          await check();
          await tap(tester, 'Make both up for me');
          await tap(tester, 'Send both numbers');
          await check();
          gateway.whoHas(noor)!
            ..status = 'Approved'
            ..name = 'Anna Testperson'
            ..visaUntil = '2027-01-27';
          await tap(tester, 'Check again');
          await tap(tester, 'Add money');
          await enter(tester, '1');
          await check();
          await enter(tester, '10000');
          await check();
          await tap(tester, 'Pay USD 122.01');
          await check();
          await enterCard(tester, german);
          await tap(tester, 'Pay USD 122.01');
          await enter(tester, '111111');
          await check();
          await tap(tester, 'Back to my wallet');
          await check();
          await tap(tester, 'Enter the code');
          await enter(tester, PretendCards.bankCode);
          await tester.pumpAndSettle(const Duration(seconds: 5)); // the message at the foot is gone
          await askWhatItCosts(tester, '50000', currency: 'Australian dollars');
          await enterCard(tester, poor);
          await tap(tester, 'Pay AUD 924.28');
          await enter(tester, PretendCards.bankCode);
          await check();
          await tap(tester, 'Back to my wallet');
          await tap(tester, 'Send back what is left');
          await check();
          gateway.cards.slow = true;
          await tap(tester, 'Send ₹10,000.00 back');
          await tester.pumpAndSettle(const Duration(seconds: 5));
          await check();
          gateway.whoHas(noor)!.move(20000000, 'Visa ····0000', gateway.now);
          await comeBack(tester);
          await check();
          await tap(tester, 'Pay a test shop');
          await check();
          await tap(tester, 'Blue Door Guest House');
          await enter(tester, '2,00,000.01');
          await check();
          await tap(tester, 'Close');
          await tap(tester, 'Freeze this wallet');
          await check();
          await tap(tester, 'Freeze it');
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
    await add(tester, 100);
    await tap(tester, 'Pay a test shop');
    await tap(tester, 'Pay ₹20.00');

    expect(find.semantics.byLabel(RegExp(r'^Asha’s Tea Stall\n21:15\npaid ₹20\.00$')), findsOne);
    expect(find.semantics.byLabel(RegExp(r'^Visa ending in 0000\n21:15\nadded ₹100\.00$')), findsOne);
    handle.dispose();
  });

  testWidgets('What went back to a card says so, and does not look like a payment to a shop', (tester) async {
    final handle = tester.ensureSemantics();
    await show(tester);
    await open(tester);
    gateway
      ..moveElsewhere(50000)
      ..moveElsewhere(-20000, kind: 'SentBack');
    await comeBack(tester);

    expect(find.text('Back to Visa ending in 0000'), findsOne);
    expect(find.text('Visa ending in 0000'), findsOne);
    expect(find.text('+₹500.00'), findsOne);
    expect(find.text('−₹200.00'), findsOne);
    expect(find.semantics.byLabel(RegExp(r'^Back to Visa ending in 0000\n21:15\nsent back ₹200\.00$')), findsOne);
    handle.dispose();
  });

  testWidgets('A screen reader can jump from heading to heading, and each is only itself', (tester) async {
    final handle = tester.ensureSemantics();
    await show(tester);
    expect(headings(), ['Rupees for your trip to India', 'This is a trial', 'Is your phone gone?']);
    await tap(tester, 'Sign up');
    expect(headings(), ['Sign up']);
    await type(tester, 'Email address', noor);
    await type(tester, 'Password', noorsPassword);
    await tap(tester, 'Send me a code');
    expect(headings(), ['Enter the code']);
    await type(tester, 'Code', gateway.code);
    await tap(tester, 'Open my wallet');
    expect(headings(), ['In your wallet\n₹0.00', 'Nothing in it yet']);
    await tap(tester, 'Enter passport and visa');
    expect(headings(), ['Your passport and visa', 'Numbers to try']);
    await tap(tester, 'Make both up for me');
    await tap(tester, 'Send both numbers');
    expect(headings(), ['In your wallet\n₹0.00', 'Who our staff are', 'Nothing in it yet']);
    await tap(tester, 'Sign out');
    await open(tester);
    await tap(tester, 'Add money');
    expect(headings(), ['Add money', 'What your card pays in']);
    await enter(tester, '5000');
    expect(headings(), ['Your card pays\nUSD 61.01', 'Cards to try']);
    await enterCard(tester, german);
    await tap(tester, 'Pay USD 61.01');
    expect(headings(), ['Your bank wants a code']);
    await tap(tester, 'Back to my wallet');
    expect(headings(), ['In your wallet\n₹0.00', 'Your bank wants a code', 'Nothing in it yet']);
    await tap(tester, 'Enter the code');
    await enter(tester, PretendCards.bankCode);
    expect(headings(), ['In your wallet\n₹5,000.00', 'Today']);
    await tap(tester, 'Send back what is left');
    expect(headings(), ['Send back what is left']);
    await tap(tester, 'Back');
    await tap(tester, 'Pay a test shop');
    expect(headings(), ['Pay a test shop']);
    await tap(tester, 'Close');
    gateway.signEverybodyOut();
    await tap(tester, 'Pay a test shop');
    await tap(tester, 'Pay ₹20.00');
    expect(headings(), ['You were signed out', 'This is a trial', 'Is your phone gone?']);
    await tap(tester, 'Freeze my wallet');
    expect(headings(), ['Freeze your wallet']);
    handle.dispose();
  });

  testWidgets('A screen reader says it by itself when no answer comes', (tester) async {
    final handle = tester.ensureSemantics();
    await show(tester);
    await open(tester);
    expect(readOut(), isEmpty);

    gateway.offline = true;
    await comeBack(tester);

    expect(readOut(), ['No answer came. Check your connection, then try again.']);
    handle.dispose();
  });
}

/// Numbers of which none is larger than the one after it.
final Matcher isSorted = predicate<List<double>>(
  (found) => [for (var i = 1; i < found.length; i++) found[i - 1] <= found[i]].every((sorted) => sorted),
  'is sorted',
);
