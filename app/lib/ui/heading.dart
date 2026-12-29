import 'package:flutter/widgets.dart';

/// A heading that a screen reader can jump to.
///
/// It stands on its own: without that, whatever text comes next would be read out as part of the heading.
class Heading extends StatelessWidget {
  const Heading(this.text, {required this.style, super.key});

  final String text;
  final TextStyle? style;

  @override
  Widget build(BuildContext context) => Semantics(container: true, header: true, child: Text(text, style: style));
}
