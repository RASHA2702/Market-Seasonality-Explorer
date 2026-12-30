import 'dart:async';

import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';

import 'on_screen.dart';
import 'pretend_gateway.dart';

/// Signing up, signing in, and freezing a wallet from where nobody is signed in.
void main() {
  setUp(() => gateway = PretendGateway());

  TextField field(WidgetTester tester, String label) => tester.widget(find.widgetWithText(TextField, label));

  /// Fills in the page that is open, and asks for a code.
  Future<void> askForCode(WidgetTester tester, String address, String password) async {
    await type(tester, 'Email address', address);
    await type(tester, 'Password', password);
    await tap(tester, 'Send me a code');
  }

  testWidgets('Somebody new signs up with an address, a password and the code from the mail', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    expect(find.text('Make one up that ends in @example.com.'), findsOneWidget);
    expect(find.text('12 characters or more, and not one you use anywhere else.'), findsOneWidget);
    await askForCode(tester, ' $noor ', noorsPassword); // with the spaces that a phone's keyboard adds

    expect(find.text('We sent a mail to noor@example.com. The code in it works until 21:25.'), findsOneWidget);
    expect(find.text('No mail is sent in this trial. This is what it would say:'), findsOneWidget);
    expect(find.text('Your code to open a wallet'), findsOneWidget);
    expect(find.textContaining('Your code is ${gateway.code}.'), findsOneWidget);
    expect(gateway.whoHas(noor), isNull);
    await type(tester, 'Code', gateway.code);
    await tap(tester, 'Open my wallet');

    expect(find.byType(TextField), findsNothing);
    expect(find.text('₹0.00'), findsOneWidget);
    expect(find.text('You are signed in as noor@example.com.'), findsOneWidget);
  });

  testWidgets('Somebody with a wallet signs in to it', (tester) async {
    gateway.moveElsewhere(50000);
    await show(tester);
    await tap(tester, 'Sign in');
    expect(find.text('Make one up that ends in @example.com.'), findsNothing, reason: 'they have one');
    await type(tester, 'Email address', gateway.maya.email);
    await type(tester, 'Password', gateway.maya.password);
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pumpAndSettle();

    expect(find.text('Your code to sign in to your wallet'), findsOneWidget);
    expect(find.text('Sign in instead'), findsNothing, reason: 'that is what this is');
    await type(tester, 'Code', '${gateway.code.substring(0, 3)} ${gateway.code.substring(3)}'); // as somebody reads it out
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pumpAndSettle();

    expect(find.text('₹500.00'), findsOneWidget);
    expect(find.text('+₹500.00'), findsOneWidget);
  });

  testWidgets('Each of the pages says what will happen', (tester) async {
    await show(tester);
    for (final (door, happens) in [
      ('Sign up', 'We mail a code to your address. Your wallet opens with it, so nobody else can open one in your name.'),
      ('Sign in', 'After this we mail a code to your address, so nobody gets in who only knows your password.'),
      (
        'Freeze my wallet',
        'No money goes in or out from then on, and everybody who is signed in is signed out. You can unfreeze it once you sign in again.',
      ),
    ]) {
      await tap(tester, door);
      expect(find.text(happens), findsOneWidget);
      await tap(tester, 'Back');
    }
  });

  testWidgets('Where mails are really sent, there is only where it went', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    gateway.answerOnceWith = PretendGateway.json({
      'ticket': 'ticket 1',
      'sentTo': noor,
      'expiresAt': '2026-12-28T09:12:00Z',
      'testMail': null,
    });
    await askForCode(tester, noor, noorsPassword);

    expect(find.textContaining('We sent a mail to noor@example.com.'), findsOneWidget);
    expect(find.textContaining('No mail is sent'), findsNothing);
  });

  testWidgets('What cannot be right is said beside the field, and nothing is sent', (tester) async {
    const wrongAddress = 'Make up an address that ends in @example.com, such as maya@example.com. Real ones are not taken.';
    await show(tester);
    await tap(tester, 'Sign up');
    await askForCode(tester, 'noor@gmail.com', 'eleven char');
    expect(find.text(wrongAddress), findsOneWidget);
    expect(find.text('Use 12 characters or more.'), findsOneWidget);

    await type(tester, 'Password', 'twelve chars');
    expect(find.text(wrongAddress), findsOneWidget);
    expect(find.text('Use 12 characters or more.'), findsNothing, reason: 'it is being put right');
    await tap(tester, 'Send me a code');
    expect(find.text(wrongAddress), findsOneWidget);
    expect(gateway.asked, isEmpty, reason: 'an address that may be real goes nowhere');
    await type(tester, 'Email address', noor);
    expect(find.text(wrongAddress), findsNothing);
    await askForCode(tester, noor, 'eleven char');
    expect(find.text('Use 12 characters or more.'), findsOneWidget);
    await tap(tester, 'Back');

    await tap(tester, 'Sign in');
    await askForCode(tester, noor, '');
    expect(find.text('Enter the password.'), findsOneWidget);
    expect(gateway.asked, isEmpty);
    await askForCode(tester, noor, 'short');
    expect(gateway.asked, hasLength(1), reason: 'which password is right only the gateway knows');
  });

  testWidgets('What the gateway says no to is said in words, and can be tried again', (tester) async {
    final handle = tester.ensureSemantics();
    await show(tester);
    await tap(tester, 'Sign in');
    expect(readOut(), isEmpty);
    await askForCode(tester, gateway.maya.email, 'not that one');
    final refusal = find.textContaining('That address and password do not belong together.');
    expect(tester.widget<Text>(refusal).style!.color, Theme.of(tester.element(refusal)).colorScheme.error);
    expect(readOut(), [startsWith('That address and password do not belong together.')]);

    gateway.offline = true;
    await askForCode(tester, gateway.maya.email, gateway.maya.password);
    expect(find.textContaining('That address and password do not belong together.'), findsNothing);
    expect(find.text('No answer came. Check your connection, then try again.'), findsOneWidget);

    gateway.offline = false;
    await tap(tester, 'Send me a code');
    expect(find.text('Enter the code'), findsOneWidget);
    await tap(tester, 'Back');
    expect(find.text('No answer came. Check your connection, then try again.'), findsNothing);
    handle.dispose();
  });

  testWidgets('While it is sent nothing can be changed, and two quick presses are one mail', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    gateway.answerOnceWith = PretendGateway.refusal('SIGN_IN_BUSY', 503);
    await askForCode(tester, noor, noorsPassword);
    expect(find.textContaining('Many people are signing in just now.'), findsOneWidget);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tester.tap(find.text('Send me a code'));
    await tester.tap(find.text('Send me a code')); // before the button can show that it was pressed
    await tester.pumpAndSettle();

    expect(find.textContaining('Many people are signing in just now.'), findsNothing, reason: 'that was about the try before');
    expect(usable(tester, 'Sending…'), isFalse);
    expect([field(tester, 'Email address').enabled, field(tester, 'Password').enabled], [false, false]);
    held.complete();
    await tester.pumpAndSettle();
    expect(find.text('Enter the code'), findsOneWidget);
    expect(gateway.asked, hasLength(2));
  });

  testWidgets('Whoever leaves before the answer comes is not taken back', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    await type(tester, 'Email address', noor);
    await type(tester, 'Password', noorsPassword);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Send me a code');
    await tap(tester, 'Back');
    held.complete();
    await tester.pumpAndSettle();

    expect(find.text('Rupees for your trip to India'), findsOneWidget);
  });

  testWidgets('A password is shown only to somebody who asks for it', (tester) async {
    final handle = tester.ensureSemantics();
    await show(tester);
    await tap(tester, 'Sign in');
    expect(field(tester, 'Password').obscureText, isTrue);

    expect(find.semantics.byLabel('Show the password'), findsOne, reason: 'a screen reader says what is shown');
    await tap(tester, 'Show');
    expect(field(tester, 'Password').obscureText, isFalse);
    expect(find.semantics.byLabel('Hide the password'), findsOne);
    await tap(tester, 'Hide');
    expect(field(tester, 'Password').obscureText, isTrue);
    handle.dispose();
  });

  testWidgets('The keyboard and whatever keeps passwords are told what each field is', (tester) async {
    await show(tester);
    for (final (door, passwordHint) in [('Sign up', AutofillHints.newPassword), ('Sign in', AutofillHints.password)]) {
      await tap(tester, door);
      final (address, password) = (field(tester, 'Email address'), field(tester, 'Password'));
      expect(address.autofillHints, [AutofillHints.email]);
      expect(address.keyboardType, TextInputType.emailAddress);
      expect(password.autofillHints, [passwordHint]);
      for (final typed in [address, password]) {
        expect([typed.autocorrect, typed.enableSuggestions], [false, false], reason: 'nobody learns these words, or changes them');
      }
      final together = find.ancestor(of: find.byWidget(address), matching: find.byType(AutofillGroup));
      expect(
        find.descendant(of: together, matching: find.byWidget(password)),
        findsOneWidget,
        reason: 'they are filled in together',
      );
      if (door == 'Sign up') {
        await tap(tester, 'Back');
      }
    }
    await askForCode(tester, gateway.maya.email, gateway.maya.password);
    expect(field(tester, 'Code').autofillHints, [AutofillHints.oneTimeCode]);
    expect(field(tester, 'Code').keyboardType, TextInputType.number);
  });

  testWidgets('No more fits in a field than the gateway takes', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    for (final (label, most) in [('Email address', 254), ('Password', 128)]) {
      await type(tester, label, 'a' * 300);
      expect(field(tester, label).controller!.text, hasLength(most));
    }
    await askForCode(tester, noor, noorsPassword);
    await type(tester, 'Code', '1 2 3 4 5 6 7 8 9');
    expect(field(tester, 'Code').controller!.text, '1 2 3 4 5 6');
  });

  testWidgets('Enter leads from the address to the password, then sends both, and then the code', (tester) async {
    await show(tester);
    await tap(tester, 'Sign in');
    await type(tester, 'Email address', gateway.maya.email);
    await pressEnter(tester);
    tester.testTextInput.enterText(gateway.maya.password);
    await pressEnter(tester);
    expect(find.text('Enter the code'), findsOneWidget);

    tester.testTextInput.enterText(gateway.code);
    await pressEnter(tester);
    expect(find.text('In your wallet'), findsOneWidget);
  });

  testWidgets('On a computer somebody can type at once, on a phone they see the page first', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    expect(tester.testTextInput.isVisible, isFalse);
    await askForCode(tester, noor, noorsPassword);
    tester.testTextInput.enterText('48');
    await tester.pumpAndSettle();
    expect(field(tester, 'Code').controller!.text, '48', reason: 'there is one thing to do on this page');
    await tap(tester, 'Back');
    await tap(tester, 'Back');

    await show(tester, size: computer);
    await tap(tester, 'Sign up');
    expect(tester.testTextInput.isVisible, isTrue);
    expect(tester.getSize(find.byType(TextField).first).width, lessThan(500), reason: 'nobody has an address as wide as a computer');
    tester.testTextInput.enterText(noor);
    await tester.pumpAndSettle();
    expect(find.text(noor), findsOneWidget);
  });

  testWidgets('Back leads to where somebody came from, and what they typed is still there', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    await askForCode(tester, noor, noorsPassword);

    await tester.binding.handlePopRoute(); // as the phone does it
    await tester.pumpAndSettle();
    expect(find.text(noor), findsOneWidget);
    expect(find.text('Send me a code'), findsOneWidget);
    await tap(tester, 'Back');
    expect(find.text('Rupees for your trip to India'), findsOneWidget);
  });

  testWidgets('Whoever signs up and has a wallet already is shown the way in', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    await askForCode(tester, gateway.maya.email, noorsPassword);
    expect(find.text('You already have a wallet'), findsOneWidget);

    await tap(tester, 'Sign in instead');
    expect(find.text('Sign in'), findsOneWidget);
    expect(field(tester, 'Email address').controller!.text, gateway.maya.email);
    expect(field(tester, 'Password').controller!.text, isEmpty);
    await tap(tester, 'Back');
    expect(find.text('Rupees for your trip to India'), findsOneWidget);
  });

  testWidgets('A code that is not the one is said, and another can be entered', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    await askForCode(tester, noor, noorsPassword);

    await type(tester, 'Code', '48a29');
    expect(field(tester, 'Code').controller!.text, '4829', reason: 'a code has no letters');
    await tap(tester, 'Open my wallet');
    expect(find.text('Enter the 6 digits.'), findsOneWidget);
    expect(gateway.asked, hasLength(1), reason: 'only the code was asked for');
    await type(tester, 'Code', '000000');
    expect(find.text('Enter the 6 digits.'), findsNothing);
    await tap(tester, 'Open my wallet');
    expect(find.text('That is not the code. Enter the 6 digits from the latest mail.'), findsOneWidget);

    await type(tester, 'Code', gateway.code);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tester.tap(find.text('Open my wallet'));
    await tester.tap(find.text('Open my wallet'));
    await tester.pumpAndSettle();
    expect(find.text('That is not the code. Enter the 6 digits from the latest mail.'), findsNothing);
    expect([usable(tester, 'Opening…'), usable(tester, 'Send another code'), usable(tester, 'Sign in instead')], [false, false, false]);
    expect(field(tester, 'Code').enabled, isFalse);
    held.complete();
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 50));
    expect(usable(tester, 'Opening…'), isFalse, reason: 'it worked, and the page is on its way out');
    await tester.pumpAndSettle();
    expect(find.text('₹0.00'), findsOneWidget);
    expect(gateway.asksFor('POST', '/v1/wallet/session'), hasLength(2));
  });

  testWidgets('Another code can be asked for, and counts instead of the first', (tester) async {
    final handle = tester.ensureSemantics();
    await show(tester);
    await tap(tester, 'Sign in');
    await askForCode(tester, gateway.maya.email, gateway.maya.password);
    expect(readOut(), isEmpty);
    await type(tester, 'Code', '000000');
    await tap(tester, 'Sign in');
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Send another code');
    expect([usable(tester, 'Sending…'), usable(tester, 'Sign in')], [false, false]);
    expect(find.textContaining('That is not the code.'), findsNothing, reason: 'that was about the code before');
    held.complete();
    await tester.pumpAndSettle();

    expect(readOut(), ['We sent another mail to maya@example.com. The code in it works until 21:25.']);
    expect(find.textContaining('Your code is ${gateway.code}.'), findsOneWidget);
    expect(field(tester, 'Code').controller!.text, isEmpty);
    expect(jsonOf(gateway.asked.last), {'email': gateway.maya.email, 'password': gateway.maya.password});
    await type(tester, 'Code', gateway.code);
    final heldAgain = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Sign in');
    expect(usable(tester, 'Signing in…'), isFalse);
    heldAgain.complete();
    await tester.pumpAndSettle();
    expect(find.text('In your wallet'), findsOneWidget);
    handle.dispose();
  });

  testWidgets('Somebody new can ask for another code as well', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    await askForCode(tester, noor, noorsPassword);

    await tap(tester, 'Send another code');
    await type(tester, 'Code', gateway.code);
    await tap(tester, 'Open my wallet');

    expect(gateway.asksFor('POST', '/v1/wallet/sign-up'), hasLength(2));
    expect(find.text('In your wallet'), findsOneWidget);
  });

  testWidgets('If there have been too many codes, that is said and the latest still counts', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    await askForCode(tester, noor, noorsPassword);
    await type(tester, 'Code', gateway.code);
    gateway.answerOnceWith = PretendGateway.refusal('TOO_MANY_CODES');
    await tap(tester, 'Send another code');

    expect(find.text('Too many codes were sent to this address. Wait an hour, or use the latest one.'), findsOneWidget);
    expect(find.textContaining('We sent a mail to'), findsOneWidget);
    expect(field(tester, 'Code').controller!.text, gateway.code);
    await tap(tester, 'Open my wallet');
    expect(find.text('₹0.00'), findsOneWidget);
  });

  testWidgets('If the answer to a code is lost, what to do is said', (tester) async {
    await show(tester);
    await tap(tester, 'Sign up');
    await askForCode(tester, noor, noorsPassword);
    await type(tester, 'Code', gateway.code);
    gateway.loseNextAnswer = true;
    await tap(tester, 'Open my wallet');
    expect(
      find.text('No answer came. Try again. If the code no longer works then, go back and sign in: it may have done its work already.'),
      findsOneWidget,
    );

    await tap(tester, 'Open my wallet');
    expect(find.text('This code no longer works. Ask for a new one.'), findsOneWidget);
    await tap(tester, 'Sign in instead');
    await type(tester, 'Password', noorsPassword);
    await tap(tester, 'Send me a code');
    await type(tester, 'Code', gateway.code);
    await tap(tester, 'Sign in');
    expect(find.text('You are signed in as noor@example.com.'), findsOneWidget);
  });

  testWidgets('A wallet can be frozen from where nobody is signed in', (tester) async {
    await show(tester);
    await tap(tester, 'Freeze my wallet');
    await type(tester, 'Email address', gateway.maya.email);
    await type(tester, 'Password', 'not that one');
    await tap(tester, 'Freeze my wallet');
    expect(find.textContaining('That address and password do not belong together.'), findsOneWidget);
    expect(gateway.maya.frozenByYouAt, isNull);

    await type(tester, 'Password', gateway.maya.password);
    final held = gateway.holdNextAnswer = Completer<void>();
    await tap(tester, 'Freeze my wallet');
    expect(usable(tester, 'Freezing…'), isFalse);
    held.complete();
    await tester.pumpAndSettle();

    expect(gateway.maya.frozenByYouAt, isNotNull);
    expect(find.text('Your wallet is frozen'), findsOneWidget);
    expect(find.text('Freeze my wallet'), findsNothing, reason: 'it is');
    expect(
      tester.getTopLeft(find.text('Sign in')).dy,
      lessThan(tester.getTopLeft(find.text('Sign up')).dy),
      reason: 'whoever comes here now has a wallet',
    );
  });
}
