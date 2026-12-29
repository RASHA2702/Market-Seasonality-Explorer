import 'dart:async';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';

/// Tests draw with the app's own font, so that what fits here fits in the app.
Future<void> testExecutable(FutureOr<void> Function() testMain) async {
  TestWidgetsFlutterBinding.ensureInitialized();
  await (FontLoader('Anek Latin')..addFont(rootBundle.load('fonts/AnekLatin.ttf'))).load();
  await testMain();
}
