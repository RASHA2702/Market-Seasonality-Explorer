import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';

/// Shows where the keyboard is only to whoever uses the keyboard.
///
/// After somebody taps or clicks, Flutter would mark the button they came from as well, and nobody could say what the mark is for.
class KeyboardFocus extends StatefulWidget {
  const KeyboardFocus({required this.child, super.key});

  final Widget child;

  /// Whether what has the keyboard is to be marked now.
  static bool get isShown => FocusManager.instance.highlightMode == FocusHighlightMode.traditional;

  @override
  State<KeyboardFocus> createState() => _KeyboardFocusState();
}

class _KeyboardFocusState extends State<KeyboardFocus> {
  @override
  void initState() {
    super.initState();
    HardwareKeyboard.instance.addHandler(_typed);
  }

  @override
  void dispose() {
    HardwareKeyboard.instance.removeHandler(_typed);
    super.dispose();
  }

  bool _typed(KeyEvent _) {
    FocusManager.instance.highlightStrategy = FocusHighlightStrategy.automatic;
    return false; // whoever the key is for gets it
  }

  void _pointed(PointerDownEvent _) => FocusManager.instance.highlightStrategy = FocusHighlightStrategy.alwaysTouch;

  @override
  Widget build(BuildContext context) => Listener(behavior: HitTestBehavior.translucent, onPointerDown: _pointed, child: widget.child);
}
