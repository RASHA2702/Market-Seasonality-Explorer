import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';

/// Shows where the keyboard is only to whoever uses the keyboard, and keeps it from going where nobody sent it.
///
/// After somebody taps or clicks, Flutter would mark the button they came from as well, and nobody could say what the mark is for.
///
/// When the button that has the keyboard goes grey or goes away, Flutter passes the keyboard to the one before it. Whoever pressed Enter twice
/// would then do two things, such as look for their money and sign out. Here it is at no button until somebody goes to one, or until theirs can be
/// pressed again.
class KeyboardFocus extends StatefulWidget {
  const KeyboardFocus({required this.child, super.key});

  final Widget child;

  /// Whether what has the keyboard is to be marked now.
  static bool get isShown => FocusManager.instance.highlightMode == FocusHighlightMode.traditional;

  @override
  State<KeyboardFocus> createState() => _KeyboardFocusState();
}

class _KeyboardFocusState extends State<KeyboardFocus> {
  /// What had the keyboard last on each page.
  final _last = Expando<FocusNode>();

  /// What has gone grey while it had the keyboard, as long as nobody went on to something else.
  FocusNode? _left;

  @override
  void initState() {
    super.initState();
    HardwareKeyboard.instance.addHandler(_typed);
    FocusManager.instance.addListener(_moved);
  }

  @override
  void dispose() {
    HardwareKeyboard.instance.removeHandler(_typed);
    FocusManager.instance.removeListener(_moved);
    _leave(null);
    super.dispose();
  }

  void _moved() {
    final now = FocusManager.instance.primaryFocus;
    final page = now is FocusScopeNode ? now : now?.enclosingScope;
    if (page == null) {
      return;
    }
    final last = _last[page];
    final isGone = last != null && last.enclosingScope == null;
    final isGrey = last != null && !last.canRequestFocus;
    _last[page] = null;
    if (isGone || isGrey) {
      // Nobody chose what has it now: nothing in this app moves the keyboard to something else on the same page.
      _leave(isGone ? null : last);
      page.requestScopeFocus(); // the Tab key goes on from there
    } else if (now is! FocusScopeNode) {
      _last[page] = now;
      _leave(null);
    }
  }

  void _leave(FocusNode? node) {
    _left?.removeListener(_changed);
    _left = node?..addListener(_changed);
  }

  void _changed() {
    final left = _left!;
    if (FocusManager.instance.primaryFocus == left.enclosingScope) {
      left.requestFocus(); // which does nothing as long as it is grey
    }
  }

  bool _typed(KeyEvent _) {
    FocusManager.instance.highlightStrategy = FocusHighlightStrategy.automatic;
    return false; // whoever the key is for gets it
  }

  void _pointed(PointerDownEvent _) => FocusManager.instance.highlightStrategy = FocusHighlightStrategy.alwaysTouch;

  @override
  Widget build(BuildContext context) => Listener(behavior: HitTestBehavior.translucent, onPointerDown: _pointed, child: widget.child);
}
