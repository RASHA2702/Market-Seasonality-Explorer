import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';
import 'package:wallet_app/ui/keyboard_focus.dart';

import 'on_screen.dart';

/// Where the keyboard is while buttons go grey, go away and come back.
void main() {
  late ValueNotifier<Map<String, VoidCallback?>> buttons;
  late List<String> pressed;

  /// A page with these buttons, one below the other. Null is for one that is grey.
  Widget pageOf(ValueNotifier<Map<String, VoidCallback?>> buttons) => Scaffold(
    body: ListenableBuilder(
      listenable: buttons,
      builder: (context, _) => Column(
        children: [
          for (final MapEntry(key: label, value: does) in buttons.value.entries)
            TextButton(key: ValueKey(label), onPressed: does, child: Text(label)),
        ],
      ),
    ),
  );

  Future<void> change(WidgetTester tester, Map<String, VoidCallback?> those) async {
    buttons.value = {...buttons.value, ...those};
    await tester.pumpAndSettle();
  }

  Future<void> takeAway(WidgetTester tester, String label) async {
    buttons.value = {...buttons.value}..remove(label);
    await tester.pumpAndSettle();
  }

  VoidCallback does(String label) =>
      () => pressed.add(label);

  Future<void> begin(WidgetTester tester) async {
    pressed = [];
    buttons = ValueNotifier({
      for (final label in const ['One', 'Two', 'Three']) label: does(label),
    });
    addTearDown(buttons.dispose);
    await tester.pumpWidget(
      MaterialApp(
        builder: (context, app) => KeyboardFocus(child: app!),
        home: pageOf(buttons),
      ),
    );
  }

  testWidgets('A button that goes grey does not pass the keyboard on, and has it again when it can be pressed', (tester) async {
    await begin(tester);
    await tabTo(tester, 'Two');
    await change(tester, {'Two': null});

    expect(atTheKeyboard(tester), isNull);
    await press(tester, LogicalKeyboardKey.enter);
    expect(pressed, isEmpty);
    await change(tester, {'Two': does('Two')});
    expect(atTheKeyboard(tester), 'Two');
    await press(tester, LogicalKeyboardKey.enter);
    expect(pressed, ['Two']);
  });

  testWidgets('Whoever has gone on meanwhile is left alone', (tester) async {
    await begin(tester);
    await tabTo(tester, 'Two');
    await change(tester, {'Two': null});
    await press(tester, LogicalKeyboardKey.tab);
    expect(atTheKeyboard(tester), 'Three');

    await change(tester, {'Two': does('Two')});

    expect(atTheKeyboard(tester), 'Three');
  });

  testWidgets('That is so as well if they are at no button any more', (tester) async {
    await begin(tester);
    await tabTo(tester, 'Two');
    await change(tester, {'Two': null});
    await press(tester, LogicalKeyboardKey.tab);
    primaryFocus!.unfocus(); // as a click beside a field does
    await tester.pumpAndSettle();

    await change(tester, {'Two': does('Two')});

    expect(atTheKeyboard(tester), isNull);
  });

  testWidgets('It is the same for the first button somebody went to', (tester) async {
    await begin(tester);
    await tabTo(tester, 'One');
    await change(tester, {'One': null});
    expect(atTheKeyboard(tester), isNull);
    await press(tester, LogicalKeyboardKey.tab);
    expect(atTheKeyboard(tester), 'Two');

    await change(tester, {'One': does('One')});
    expect(atTheKeyboard(tester), 'Two');
  });

  testWidgets('A button that goes away does not pass the keyboard on either, and the Tab key goes on from there', (tester) async {
    await begin(tester);
    await tabTo(tester, 'Two');
    await takeAway(tester, 'Two');

    expect(atTheKeyboard(tester), isNull);
    await press(tester, LogicalKeyboardKey.enter);
    expect(pressed, isEmpty);
    await change(tester, {'Two': does('Two')});
    expect(atTheKeyboard(tester), isNull, reason: 'that is a new one');
    await takeAway(tester, 'Two');
    await press(tester, LogicalKeyboardKey.tab);
    expect(atTheKeyboard(tester), 'Three');
  });

  testWidgets('Whoever comes back from another page is at the button that led there', (tester) async {
    await begin(tester);
    final other = ValueNotifier<Map<String, VoidCallback?>>({});
    addTearDown(other.dispose);
    final navigator = tester.state<NavigatorState>(find.byType(Navigator));
    other.value = {'Back': navigator.pop};
    await change(tester, {'Two': () => navigator.push(MaterialPageRoute<void>(builder: (context) => pageOf(other)))});
    await tabTo(tester, 'Two');
    await press(tester, LogicalKeyboardKey.enter);
    expect(atTheKeyboard(tester), isNull);
    await tabTo(tester, 'Back');
    await press(tester, LogicalKeyboardKey.enter);
    expect(atTheKeyboard(tester), 'Two');

    await press(tester, LogicalKeyboardKey.enter);
    await change(tester, {'Two': null});
    await tabTo(tester, 'Back');
    await press(tester, LogicalKeyboardKey.enter);
    expect(atTheKeyboard(tester), isNull, reason: 'it is grey now');
    await change(tester, {'Two': () => navigator.push(MaterialPageRoute<void>(builder: (context) => pageOf(other)))});
    expect(atTheKeyboard(tester), 'Two');

    await press(tester, LogicalKeyboardKey.enter);
    await takeAway(tester, 'Two');
    await tabTo(tester, 'Back');
    await press(tester, LogicalKeyboardKey.enter);
    expect(atTheKeyboard(tester), isNull, reason: 'it is gone');
  });

  testWidgets('A button on a page below does not take the keyboard from the page above', (tester) async {
    await begin(tester);
    final other = ValueNotifier<Map<String, VoidCallback?>>({'There': does('There')});
    addTearDown(other.dispose);
    final navigator = tester.state<NavigatorState>(find.byType(Navigator));
    await tabTo(tester, 'One');
    await change(tester, {'One': null});
    navigator.push(PageRouteBuilder<void>(opaque: false, pageBuilder: (context, _, _) => pageOf(other))).ignore(); // as a sheet is
    await tester.pumpAndSettle();

    await change(tester, {'One': does('One')});

    expect(atTheKeyboard(tester), isNull);
    await press(tester, LogicalKeyboardKey.enter);
    expect(pressed, isEmpty);
    await press(tester, LogicalKeyboardKey.tab);
    expect(atTheKeyboard(tester), 'There');
  });

  testWidgets('Once it is gone it does nothing more, and Flutter passes the keyboard to the button before', (tester) async {
    await begin(tester);
    await tabTo(tester, 'Two');
    await change(tester, {'Two': null});
    await tester.pumpWidget(MaterialApp(home: pageOf(buttons))); // the same page, and nobody watches over it

    await change(tester, {'Two': does('Two')});
    expect(atTheKeyboard(tester), isNull);
    await tabTo(tester, 'One');
    await tabTo(tester, 'Two');
    await change(tester, {'Two': null});
    expect(atTheKeyboard(tester), 'One', reason: 'if not, there is no need for the rule any more');
  });
}
