import 'dart:async';

import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';

/// Notices when nobody is here any more: nothing was touched, scrolled or typed for as long as [after] says.
///
/// Somebody may have opened their wallet on a computer that others use as well, and walked away.
class Away extends StatefulWidget {
  const Away({required this.after, required this.onAway, required this.child, super.key});

  /// Null while it does not matter whether anybody is here.
  final Duration? after;
  final VoidCallback onAway;
  final Widget child;

  @override
  State<Away> createState() => _AwayState();
}

class _AwayState extends State<Away> {
  Timer? _waiting;

  @override
  void initState() {
    super.initState();
    HardwareKeyboard.instance.addHandler(_typed);
    _someoneIsHere();
  }

  @override
  void didUpdateWidget(Away old) {
    super.didUpdateWidget(old);
    if (widget.after != old.after) {
      _someoneIsHere();
    }
  }

  @override
  void dispose() {
    HardwareKeyboard.instance.removeHandler(_typed);
    _waiting?.cancel();
    super.dispose();
  }

  void _someoneIsHere() {
    _waiting?.cancel();
    _waiting = widget.after == null ? null : Timer(widget.after!, () => widget.onAway());
  }

  bool _typed(KeyEvent _) {
    _someoneIsHere();
    return false; // whoever the key is for gets it
  }

  @override
  Widget build(BuildContext context) => Listener(
    behavior: HitTestBehavior.translucent,
    onPointerDown: (_) => _someoneIsHere(),
    onPointerSignal: (_) => _someoneIsHere(),
    onPointerPanZoomStart: (_) => _someoneIsHere(),
    child: widget.child,
  );
}
