import 'package:flutter/gestures.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';
import 'package:wallet_app/ui/away.dart';

void main() {
  const aWhile = Duration(minutes: 30);
  const nearly = Duration(minutes: 29);
  const rest = Duration(minutes: 1, seconds: 1);
  late int timesAway;

  Future<void> wait(WidgetTester tester, {Duration? after = aWhile}) => tester.pumpWidget(
    MaterialApp(
      home: Away(after: after, onAway: () => timesAway++, child: const SizedBox.expand()),
    ),
  );

  setUp(() => timesAway = 0);

  testWidgets('When nothing was touched for a while, nobody is here any more, and that is said once', (tester) async {
    await wait(tester);
    await tester.pump(nearly);
    expect(timesAway, 0);
    await tester.pump(rest);
    expect(timesAway, 1);
    await tester.pump(aWhile * 3);
    expect(timesAway, 1);
  });

  for (final (what, does) in <(String, Future<void> Function(WidgetTester))>[
    ('touches it', (tester) => tester.tapAt(const Offset(100, 100))),
    ('presses a key', (tester) => tester.sendKeyEvent(LogicalKeyboardKey.keyA)),
    (
      'turns the wheel',
      (tester) async {
        final mouse = TestPointer(1, PointerDeviceKind.mouse)..hover(const Offset(100, 100));
        await tester.sendEventToBinding(mouse.scroll(const Offset(0, 20)));
      },
    ),
    ('moves two fingers on a trackpad', (tester) => tester.trackpadFlingFrom(const Offset(100, 100), const Offset(0, 100), 500)),
  ]) {
    testWidgets('Whoever $what is here', (tester) async {
      await wait(tester);
      await tester.pump(nearly);
      await does(tester);
      await tester.pump(nearly);
      expect(timesAway, 0);
      await tester.pump(rest);
      expect(timesAway, 1);
    });
  }

  testWidgets('A key that was pressed is still for whatever else there is', (tester) async {
    await wait(tester);

    expect(await tester.sendKeyEvent(LogicalKeyboardKey.keyA), isFalse);
  });

  testWidgets('Once it is gone, a key that is pressed is none of its business', (tester) async {
    await wait(tester);
    await tester.pumpWidget(const SizedBox());

    await tester.sendKeyEvent(LogicalKeyboardKey.keyA);

    await tester.pump(aWhile * 2);
    expect(timesAway, 0);
  });

  testWidgets('It matters only while somebody is signed in, and counts from then', (tester) async {
    await wait(tester, after: null);
    await tester.pump(aWhile * 2);
    expect(timesAway, 0);

    await wait(tester);
    await tester.pump(nearly);
    await wait(tester); // drawn again
    await tester.pump(rest);
    expect(timesAway, 1);

    await wait(tester, after: null);
    await wait(tester);
    await wait(tester, after: null);
    await tester.pump(aWhile * 2);
    expect(timesAway, 1);
  });
}
