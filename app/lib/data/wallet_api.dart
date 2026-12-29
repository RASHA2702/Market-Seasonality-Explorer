import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;

import 'money.dart';

/// What is in a wallet, whose it is, and the most it may hold.
final class Wallet {
  const Wallet({required this.holder, required this.balance, required this.mostItMayHold});

  final String holder;
  final Money balance;
  final Money mostItMayHold;

  /// What still fits in.
  Money get room => balance > mostItMayHold ? balance.whole(0) : mostItMayHold - balance;
}

/// One change of the balance: money added, or a shop paid.
final class Movement {
  const Movement({required this.number, required this.moneyIn, required this.amount, required this.description, required this.at});

  /// Counts the movements of a wallet from 1.
  final int number;
  final bool moneyIn;
  final Money amount;
  final String description;
  final DateTime at;
}

/// Part of the statement, the latest first. [next] is what to ask for to see the part after it; null at the end.
typedef MovementPage = ({List<Movement> movements, int? next});

/// Why something could not be done.
sealed class WalletProblem implements Exception {
  const WalletProblem();
}

/// The gateway said no, and why. This try did nothing.
final class Refused extends WalletProblem {
  const Refused(this.code);

  final String code;

  /// Whether the wallet's own rules said no. They come after a look for the same request, so then an earlier try of it that got no answer
  /// was not done either. Any other no, such as for asking too often, says nothing about that.
  bool get settlesEarlierTries => code == 'NOT_ENOUGH_MONEY' || code == 'WALLET_FULL';

  @override
  String toString() => 'Refused: $code';
}

/// No answer came, or none that can be understood. Whether anything happened is not known.
final class NoAnswer extends WalletProblem {
  const NoAnswer();
}

/// The gateway does not know this app any more, so the wallet cannot be used from here.
final class SessionOver extends WalletProblem {
  const SessionOver();
}

/// The gateway's part for wallets, as this app uses it. Every failure comes out as a [WalletProblem].
class WalletApi {
  WalletApi(this._server, this._http, {this.patience = const Duration(seconds: 20)});

  final Uri _server;
  final http.Client _http;

  /// How long to wait for an answer.
  final Duration patience;

  /// Opens a wallet for a made-up person. The token opens it from now on, and is given only here.
  Future<({String token, Wallet wallet})> open() async {
    final answer = await _send('POST', 'v1/sandbox/wallets');
    return _read(() => (token: answer['token'] as String, wallet: _wallet(answer['wallet'] as Map<String, dynamic>)));
  }

  Future<Wallet> wallet(String token) async {
    final answer = await _send('GET', 'v1/wallet', token: token);
    return _read(() => _wallet(answer));
  }

  Future<MovementPage> movements(String token, {int? before}) async {
    final answer = await _send('GET', before == null ? 'v1/wallet/movements' : 'v1/wallet/movements?before=$before', token: token);
    return _read(
      () => (
        movements: [for (final movement in answer['movements'] as List<dynamic>) _movement(movement as Map<String, dynamic>)],
        next: answer['next'] as int?,
      ),
    );
  }

  /// Adds test money. Asked again with the same [key], nothing happens twice.
  Future<Movement> addMoney(String token, Money amount, {required String key}) async {
    final answer = await _send('POST', 'v1/sandbox/wallet/money', token: token, key: key, body: {'amount': amount.toGateway()});
    return _read(() => _movement(answer));
  }

  /// Pays a test shop. Asked again with the same [key], nothing happens twice.
  Future<Movement> pay(String token, String shop, Money amount, {required String key}) async {
    final body = {'shop': shop, 'amount': amount.toGateway()};
    final answer = await _send('POST', 'v1/sandbox/wallet/payments', token: token, key: key, body: body);
    return _read(() => _movement(answer));
  }

  /// From now on the token opens nothing.
  Future<void> endSession(String token) => _send('DELETE', 'v1/wallet/session', token: token);

  Future<Map<String, dynamic>> _send(String method, String path, {String? token, String? key, Map<String, String>? body}) async {
    final request = http.Request(method, _server.resolve(path));
    if (token != null) {
      request.headers['Authorization'] = 'Bearer $token';
    }
    if (key != null) {
      request.headers['Idempotency-Key'] = key;
    }
    if (body != null) {
      request.headers['Content-Type'] = 'application/json';
      request.bodyBytes = utf8.encode(jsonEncode(body));
    }

    final int status;
    final Object? answer;
    try {
      final response = await _http.send(request).then(http.Response.fromStream).timeout(patience);
      status = response.statusCode;
      answer = response.bodyBytes.isEmpty ? null : jsonDecode(utf8.decode(response.bodyBytes));
    } on Exception {
      throw const NoAnswer();
    }

    if (status >= 200 && status < 300) {
      return answer is Map<String, dynamic> ? answer : const {}; // what is missing in it is found out where it is read
    }

    if (status == 401) {
      throw const SessionOver();
    }

    // Only an answer with a code comes from the gateway's rules. Anything else (a proxy's page, a crash) says nothing about what happened.
    throw switch (answer) {
      {'error': {'code': final String code}} when code != 'INTERNAL_ERROR' => Refused(code),
      _ => const NoAnswer(),
    };
  }

  static T _read<T>(T Function() read) {
    try {
      return read();
    } on FormatException {
      throw const NoAnswer();
    } on TypeError {
      throw const NoAnswer();
    }
  }

  static Wallet _wallet(Map<String, dynamic> fields) => Wallet(
    holder: fields['holderName'] as String,
    balance: switch (fields['balances']) {
      [final Map<String, dynamic> only, ...] => _amount(only),
      final none => throw FormatException('No balance', none),
    },
    mostItMayHold: _amount(fields['mostItMayHold'] as Map<String, dynamic>),
  );

  static Money _amount(Map<String, dynamic> fields) => Money.fromGateway(fields['asset'] as String, fields['amount'] as String);

  static Movement _movement(Map<String, dynamic> fields) => Movement(
    number: fields['number'] as int,
    moneyIn: switch (fields['kind']) {
      'MoneyAdded' => true,
      'Payment' => false,
      final kind => throw FormatException('Unknown movement', kind),
    },
    amount: _amount(fields),
    description: fields['description'] as String,
    at: DateTime.parse(fields['at'] as String),
  );
}
