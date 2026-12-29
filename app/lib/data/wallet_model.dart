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

/// Why nobody is signed in any more, although somebody was.
enum SignedOut {
  /// The gateway does not know this app any more, or nobody has used it for a while.
  over,

  /// The wallet was frozen from here, which signs everybody out.
  frozen,
}

/// The wallet of whoever is signed in, if anybody is, and what they can do with it.
///
/// What opens the wallet is kept in memory only, so closing the app signs out. That leaves nothing behind on a computer that somebody else
/// uses.
class WalletModel extends ChangeNotifier {
  WalletModel(this._api);

  final WalletApi _api;
  String? _token;
  Duration? _idle;
  int? _next;
  bool _disposed = false;

  /// What has been asked for and is not done yet, one after another: what is read after a payment then always has the payment in it.
  Future<void> _turns = Future.value();
  int _waiting = 0;

  /// Every try to move money, from when it is sent until the wallet was read after its end. Until then the wallet may lack it.
  final Set<Completer<void>> _tries = {};

  Wallet? _wallet;
  List<Movement>? _movements;
  WalletProblem? _problem;
  SignedOut? _signedOut;
  int? _fresh;

  /// Null while nobody is signed in.
  Wallet? get wallet => _wallet;

  /// The latest first. Null until they were read.
  List<Movement>? get movements => _movements;

  /// Whether there are movements before the ones in [movements].
  bool get hasEarlier => _next != null;

  /// What went wrong when the wallet was last read. What goes wrong with anything else goes to who asked for it.
  WalletProblem? get problem => _problem;

  bool get busy => _waiting > 0;

  /// Whether something was asked for here that may be missing in [wallet]: from when it is sent until the wallet is read after it. Nothing
  /// else should be asked for in between, or a person who sees no trace of a payment makes it a second time.
  bool get behind => _tries.isNotEmpty;

  /// After how long without anybody here to sign out. The gateway does so too when it was asked nothing for as long. Null while nobody is
  /// signed in.
  Duration? get idle => _idle;

  /// Why nobody is signed in any more. Null if nobody was, or they signed out themselves.
  SignedOut? get signedOut => _signedOut;

  /// The number of the movement that was made last from here, to point it out once.
  int? get fresh => _fresh;

  /// Asks for a wallet for somebody new. They get a code, and [enterCode] opens the wallet with it. Throws a [WalletProblem], like
  /// everything below that says nothing else.
  Future<CodeSent> signUp(String email, String password) => _api.signUp(email, password);

  /// Asks for the code to sign in with.
  Future<CodeSent> signIn(String email, String password) => _api.signIn(email, password);

  /// Signs in with the code that was sent, and reads the wallet.
  Future<void> enterCode(CodeSent sent, String code) async {
    final opened = await _api.enterCode(sent.ticket, code);
    _forget();
    _token = opened.token;
    _idle = opened.idle;
    _wallet = opened.wallet;
    _signedOut = null;
    await refresh();
  }

  /// Freezes the wallet of somebody who is not signed in here.
  Future<void> freezeWithoutSigningIn(String email, String password) async {
    await _api.freezeWithoutSigningIn(email, password);
    _signedOut = SignedOut.frozen;
    _tell();
  }

  /// Reads the wallet and the latest movements again. What goes wrong is in [problem].
  Future<void> refresh() => _token == null ? Future.value() : _inTurn(_read);

  /// Adds the movements before the ones in [movements]. What goes wrong is in [problem].
  Future<void> showEarlier() => _inTurn(() async {
    final next = _next;
    late final MovementPage page;
    if (next != null && await _asHolder((token) async => page = await _api.movements(token, before: next))) {
      _movements = [...?_movements, ...page.movements];
      _next = page.next;
    }
  });

  /// Has a passport and a visa checked, and reads the wallet again whatever came of it: when no answer came, that says whether they arrived.
  Future<void> sendPapers({required String passport, required String visa}) async {
    try {
      await _asHolder((token) => _api.sendPapers(token, passport: passport, visa: visa));
    } finally {
      _tell();
      await refresh();
    }
  }

  /// Freezes the wallet. That signs everybody out, here too.
  Future<void> freeze() async {
    try {
      if (await _asHolder(_api.freeze)) {
        _forget();
        _signedOut = SignedOut.frozen;
      }
    } on NoAnswer {
      await refresh(); // if it was done after all, nobody is signed in here any more
      rethrow;
    } finally {
      _tell();
    }
  }

  /// Lifts the freeze, and reads the wallet again whatever came of it. What goes wrong is in [problem].
  Future<void> unfreeze() => _inTurn(() async {
    try {
      await _asHolder(_api.unfreeze);
    } finally {
      await _read();
    }
  });

  /// Adds money or pays a shop, then reads the wallet again. When it throws, it did not happen, or may not have happened.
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

  /// Signs out. The gateway is told, so that what opened the wallet opens nothing any more; if it cannot be told, the app forgets it all the
  /// same. [away] says that nobody asked for this, but that nobody was here any more.
  Future<void> signOut({bool away = false}) async {
    final token = _token;
    if (token == null) {
      return;
    }

    _forget();
    _problem = null;
    _signedOut = away ? SignedOut.over : null;
    _tell();
    try {
      await _api.endSession(token);
    } on WalletProblem {
      // Nobody has the token now.
    }
  }

  Future<void> _read() async {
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
  }

  /// Asks the gateway something about the wallet of whoever is signed in. False if nobody is, or if they signed out before the answer came.
  /// Whoever uses this tells the listeners afterwards.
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
        _signedOut = SignedOut.over;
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
        // The screen says so: see [signedOut].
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
    _idle = null;
    _wallet = null;
    _movements = null;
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
