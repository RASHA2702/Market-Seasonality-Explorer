import 'package:material_ui/material_ui.dart';

import 'look.dart';

/// The hem of the indigo field: the row of small temple towers that runs along the edge of many a sari. The page's own colour reaches
/// into the field with it.
class Hem extends StatelessWidget {
  /// Along the lower edge of a field above the page.
  const Hem.below({super.key}) : _quarterTurns = 0;

  /// Along the edge of a field that has the page beside it.
  const Hem.beside({super.key}) : _quarterTurns = 3;

  static const double depth = 26;

  final int _quarterTurns;

  @override
  Widget build(BuildContext context) => RotatedBox(
    quarterTurns: _quarterTurns,
    child: SizedBox(
      height: depth,
      width: double.infinity,
      child: CustomPaint(painter: _HemPainter(Look.of(context).field, Look.of(context).print, Theme.of(context).colorScheme.surface)),
    ),
  );
}

class _HemPainter extends CustomPainter {
  const _HemPainter(this.field, this.print, this.page);

  final Color field;
  final Color print;
  final Color page;

  @override
  void paint(Canvas canvas, Size size) {
    canvas.drawRect(Offset.zero & size, Paint()..color = field);
    final towers = (size.width / 15).round().clamp(1, 1000);
    final width = size.width / towers;
    final line = Paint()
      ..color = print
      ..strokeWidth = 1.5;
    canvas.drawLine(const Offset(0, 1), Offset(size.width, 1), line);
    final dot = Paint()..color = print;
    final edge = Path()..moveTo(0, size.height);
    for (var i = 0; i < towers; i++) {
      final middle = (i + 0.5) * width;
      canvas.drawCircle(Offset(middle, size.height - 18), 1.8, dot);
      edge
        ..lineTo(middle, size.height - 13)
        ..lineTo((i + 1) * width, size.height);
    }
    canvas.drawPath(edge..close(), Paint()..color = page);
  }

  @override
  bool shouldRepaint(_HemPainter old) => old.field != field || old.print != print || old.page != page;
}
