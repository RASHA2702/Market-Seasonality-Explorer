import 'package:material_ui/material_ui.dart';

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

/// What a page is for: its heading, and what to know before anything is done on it.
class PageHead extends StatelessWidget {
  const PageHead(this.heading, this.text, {this.isNews = false, super.key});

  final String heading;
  final String text;

  /// Whether [text] says something new on a page that is open already. Then a screen reader says it by itself.
  final bool isNews;

  @override
  Widget build(BuildContext context) {
    final styles = Theme.of(context).textTheme;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Heading(heading, style: styles.headlineMedium),
        const SizedBox(height: 12),
        Semantics(
          container: isNews,
          liveRegion: isNews,
          child: Text(text, style: styles.bodyLarge),
        ),
      ],
    );
  }
}
