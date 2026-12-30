import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';
import 'package:wallet_app/ui/heading.dart';

import 'on_screen.dart';

void main() {
  testWidgets('A heading is only itself to a screen reader, whatever stands beside it', (tester) async {
    final handle = tester.ensureSemantics();
    const three = Column(children: [Text('Before it'), Heading('Its words', style: null), Text('After it')]);
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(body: ListView(children: const [three])),
      ),
    );

    expect(headings(), ['Its words']);
    handle.dispose();
  });
}
