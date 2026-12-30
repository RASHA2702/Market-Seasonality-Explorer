import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';
import 'package:wallet_app/ui/form_parts.dart';

import 'on_screen.dart';

void main() {
  testWidgets('A screen reader says what went wrong, and nothing that stands beside it', (tester) async {
    final handle = tester.ensureSemantics();
    const three = Column(children: [Text('Before it'), Wrong('It went wrong.'), Text('After it')]);
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(body: ListView(children: const [three])),
      ),
    );

    expect(readOut(), ['It went wrong.']);
    handle.dispose();
  });
}
