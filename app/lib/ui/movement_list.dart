import 'package:material_ui/material_ui.dart';

import '../data/wallet_api.dart';
import 'heading.dart';
import 'look.dart';
import 'words.dart';

/// Where the money came from and went to, the latest first, under the day it happened on.
class MovementList extends StatelessWidget {
  const MovementList({required this.movements, required this.now, this.fresh, super.key});

  final List<Movement> movements;
  final DateTime now;

  /// The number of the movement that was just made here, if any.
  final int? fresh;

  @override
  Widget build(BuildContext context) {
    final text = Theme.of(context).textTheme;
    if (movements.isEmpty) {
      return Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Heading('Nothing in it yet', style: text.titleLarge),
          const SizedBox(height: 8),
          Text('Add test money, then pay a shop with it. Each movement is listed here.', style: text.bodyLarge),
        ],
      );
    }

    String? day;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        for (final movement in movements) ...[
          if (sayDay(movement.at.toLocal(), now: now) case final said when said != day)
            Padding(
              padding: EdgeInsets.only(top: day == null ? 0 : 24, bottom: 4),
              child: Heading(day = said, style: text.titleLarge),
            ),
          _MovementRow(movement, key: ValueKey(movement.number), fresh: movement.number == fresh),
        ],
      ],
    );
  }
}

class _MovementRow extends StatelessWidget {
  const _MovementRow(this.movement, {required this.fresh, super.key});

  final Movement movement;
  final bool fresh;

  @override
  Widget build(BuildContext context) {
    final look = Look.of(context);
    final text = Theme.of(context).textTheme;
    final time = MaterialLocalizations.of(context)
        .formatTimeOfDay(TimeOfDay.fromDateTime(movement.at.toLocal()), alwaysUse24HourFormat: MediaQuery.alwaysUse24HourFormatOf(context));
    final row = MergeSemantics(
      child: Padding(
        padding: const EdgeInsets.symmetric(vertical: 10),
        child: Wrap(
          alignment: WrapAlignment.spaceBetween,
          crossAxisAlignment: WrapCrossAlignment.center,
          spacing: 16,
          children: [
            Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(movement.description, style: text.titleMedium),
                Text(time, style: text.bodyMedium?.copyWith(color: look.muted)),
              ],
            ),
            Text(
              movement.moneyIn ? '+${movement.amount}' : '−${movement.amount}',
              semanticsLabel: movement.moneyIn ? 'added ${movement.amount}' : 'paid ${movement.amount}',
              style: text.titleMedium?.copyWith(color: movement.moneyIn ? look.moneyIn : null, fontFeatures: evenDigits),
            ),
          ],
        ),
      ),
    );
    if (!fresh || MediaQuery.disableAnimationsOf(context)) {
      return row;
    }

    // What was just done stands on marigold for a moment.
    return TweenAnimationBuilder<double>(
      tween: Tween(begin: 1, end: 0),
      duration: const Duration(milliseconds: 1800),
      curve: Curves.easeIn,
      builder: (context, left, child) => Stack(
        clipBehavior: Clip.none,
        children: [
          Positioned.fill(
            left: -12,
            right: -12,
            child: DecoratedBox(
              decoration: BoxDecoration(
                color: look.strip.withValues(alpha: 0.38 * left),
                borderRadius: BorderRadius.circular(8),
              ),
            ),
          ),
          child!,
        ],
      ),
      child: SizedBox(width: double.infinity, child: row),
    );
  }
}
