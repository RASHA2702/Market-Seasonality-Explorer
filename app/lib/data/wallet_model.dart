import 'dart:async';
import 'dart:math';

import 'package:flutter/foundation.dart';

import 'money.dart';
import 'wallet_api.dart';

/// Money to add, or a shop to pay. It has one key for as long as it is asked for, so it is done once however often it is sent.
final class MoneyRequest {
  MoneyRequest.add(this.amount) : shop = null;

  MoneyRequest.pay(String this.shop, this.amount);

  final String? shop;
  final Money amount;
  final String key = _newKey();

  static String _newKey() {
    final random = Random.secure();
    return [for (var i = 0; i < 16; i++) random.nextInt(256).toRadixString(16).padLeft(2, '0')].join();
  }
}

/// The wallet this app has open, if any, and what it can do with it.
///
/// What opens the wallet is kept in memory only: when the app is closed, the wallet is closed too. That is enough for test money, and
/// leaves nothing behind on a computer that somebody else uses.
class WalletModel extends ChangeNotifier {
  WalletModel(this._api);

  final WalletApi _api;
  String? _token;
  int? _next;
  bool _disposed = false;

  /// What has been asked for and is not done yet, one after another: what is read after a payment then always has the payment in it.
  Future<void> _turns = Future.value();
  int _waiting = 0;

  /// Every try to move money, from when it is sent until the wallet was read after its end. Until then the wallet may lack it.
  final Set<Completer<void>> _tries = {};

  Wallet? _wallet;
  List<Movement> _movements = const [];
  WalletProblem? _problem;
  bool _ended = false;
  int? _fresh;

  /// Null while no wallet is open.
  Wallet? get wallet => _wallet;

  /// The latest first.
  List<Movement> get movements => _movements;

  /// Whether there are movements before the ones in [movements].
  bool get hasEarlier => _next != null;

  /// What went wrong when the wallet was last opened or read. What goes wrong with a [MoneyRequest] goes to who asked for it.
  WalletProblem? get problem => _problem;

  bool get busy => _waiting > 0;

  /// Whether something was asked for here that may be missing in [wallet]: from when it is sent until the wallet is read after it. Nothing
  /// else should be asked for in between, or a person who sees no trace of a payment makes it a second time.
  bool get behind => _tries.isNotEmpty;

  /// Whether a wallet was open here and the gateway no longer lets this app use it.
  bool get ended => _ended;

  /// The number of the movement that was made last from here, to point it out once.
  int? get fresh => _fresh;

  Future<void> open() async {
    if (busy || _token != null) {
      return;
    }

    await _inTurn(() async {
      final opened = await _api.open();
      _token = opened.token;
      _wallet = opened.wallet;
      _ended = false;
    });
  }

  /// Reads the balance and the latest movements again.
  Future<void> refresh() => _token == null
      ? Future.value()
      : _inTurn(() async {
          final ended = _tries.where((tried) => tried.isCompleted).toList();
          late final Wallet wallet;
          late final MovementPage page;
          final read = await _asHolder((token) async {
            await Future.wait([_api.wallet(token).then((read) => wallet = read), _api.movements(token).then((read) => page = read)]);
          });
          if (read) {
            _wallet = wallet;
            _movements = page.movements;
            _next = page.next;
            _tries.removeAll(ended);
          }
        });

  Future<void> showEarlier() => _inTurn(() async {
    final next = _next;
    late final MovementPage page;
    if (next != null && await _asHolder((token) async => page = await _api.movements(token, before: next))) {
      _movements = [..._movements, ...page.movements];
      _next = page.next;
    }
  });

  /// Adds money or pays a shop, then reads the wallet again. Throws a [WalletProblem] if it did not happen, or may not have happened.
  Future<void> move(MoneyRequest request) async {
    if (_token == null) {
      return;
    }

    final tried = Completer<void>();
    _tries.add(tried);
    _turns = Future.wait([_turns, tried.future]); // what is asked for from now on is read after it
    _tell();
    late final Movement made;
    final bool moved;
    try {
      moved = await _asHolder((token) async {
        made = switch (request.shop) {
          null => await _api.addMoney(token, request.amount, key: request.key),
          final shop => await _api.pay(token, shop, request.amount, key: request.key),
        };
      });
    } on Refused {
      _tries.remove(tried); // it did nothing
      rethrow;
    } finally {
      tried.complete();
      _tell();
    }
    if (moved) {
      _fresh = made.number;
      await refresh();
    }
  }

  /// Closes the wallet. The gateway is told, so that what opened it opens nothing any more; if it cannot be told, the app forgets it all
  /// the same.
  Future<void> close() async {
    final token = _token;
    if (token == null) {
      return;
    }

    _forget();
    _problem = null;
    _tell();
    try {
      await _api.endSession(token);
    } on WalletProblem {
      // Nobody has the token now.
    }
  }

  /// Asks the gateway something about the wallet that is open. False if there is none, or if it was closed before the answer came. Whoever
  /// uses this tells the listeners afterwards.
  Future<bool> _asHolder(Future<void> Function(String token) ask) async {
    final token = _token;
    if (token == null) {
      return false;
    }

    try {
      await ask(token);
    } on SessionOver {
      if (token == _token) {
        _forget();
        _ended = true;
      }
      rethrow;
    }
    return token == _token;
  }

  Future<void> _inTurn(Future<void> Function() work) {
    _waiting++;
    _problem = null;
    _tell();
    final turn = _turns.then((_) async {
      try {
        await work();
      } on SessionOver {
        // The screen says so: see [ended].
      } on WalletProblem catch (problem) {
        _problem = problem;
      } finally {
        _waiting--;
        _tell();
      }
    });
    _turns = turn.then((_) {}, onError: (_) {}); // a fault in one does not stop what comes after it
    return turn;
  }

  void _forget() {
    _token = null;
    _wallet = null;
    _movements = const [];
    _next = null;
    _fresh = null;
    _tries.clear();
  }

  void _tell() {
    if (!_disposed) {
      notifyListeners();
    }
  }

  @override
  void dispose() {
    _disposed = true;
    super.dispose();
  }
}
