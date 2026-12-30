import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;

import 'money.dart';

/// What has to happen before money can go in or out of a wallet.
enum Hurdle {
  /// The gateway's staff froze it, and only they release it.
  frozenByStaff,

  /// Whoever it belongs to froze it.
  frozen,

  /// Nobody has seen a passport and a visa yet.
  noPapers,

  /// Staff look at the passport and the visa.
  underReview,

  /// Staff did not accept them, so there have to be others.
  notAccepted,

  /// The visa has ended.
  visaOver;

  /// Whether the next step is to enter a passport and a visa.
  bool get needsPapers => this == noPapers || this == notAccepted || this == visaOver;
}

/// Whoever a wallet belongs to.
final class Person {
  const Person({required this.email, this.hurdle, this.passport, this.visa, this.name, this.visaUntil, this.frozenAt});

  final String email;

  /// Null when money can go in and out.
  final Hurdle? hurdle;

  /// The last characters of the numbers that were entered last. There is no more of them.
  final String? passport;
  final String? visa;

  /// As it stands in the passport. Known once that was accepted, like [visaUntil].
  final String? name;

  /// The last day on which they may be in India: a day there, and no moment.
  final DateTime? visaUntil;

  /// Since when the wallet has been frozen, by whoever [hurdle] says.
  final DateTime? frozenAt;
}

/// What is in a wallet, whose it is, and the most it may hold.
final class Wallet {
  const Wallet({required this.person, required this.balance, required this.mostItMayHold});

  final Person person;
  final Money balance;
  final Money mostItMayHold;

  /// What still fits in.
  Money get room => balance > mostItMayHold ? balance.whole(0) : mostItMayHold - balance;
}

/// What changed a balance: money was added, a shop was paid, or what was left went back to the card it came from.
enum MovementKind { added, paid, sentBack }

/// One change of the balance.
final class Movement {
  const Movement({required this.number, required this.kind, required this.amount, required this.description, required this.at});

  /// Counts the movements of a wallet from 1.
  final int number;
  final MovementKind kind;
  final Money amount;

  /// The shop, or the card.
  final String description;
  final DateTime at;
}

/// A code went to an address. The [ticket] belongs to it, and the two are sent back together.
///
/// The sandbox mails nothing. There the mail is here instead: [testMail].
final class CodeSent {
  const CodeSent({required this.ticket, required this.sentTo, required this.worksUntil, this.testMail});

  final String ticket;
  final String sentTo;
  final DateTime worksUntil;
  final ({String subject, String text})? testMail;
}

/// Somebody is signed in: [token] opens their wallet until nothing was asked with it for [idle].
typedef SignedIn = ({String token, Duration idle, Wallet wallet});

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
  bool get settlesEarlierTries =>
      const {'NOT_ENOUGH_MONEY', 'WALLET_FULL', 'WALLET_FROZEN', 'PAPERS_NOT_APPROVED', 'VISA_OVER'}.contains(code);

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

  /// Asks for a wallet for somebody new. A code goes to their address, and there is no wallet before it comes back.
  Future<CodeSent> signUp(String email, String password) => _askForCode('v1/wallet/sign-up', email, password);

  /// Asks for the code that somebody with a wallet signs in with.
  Future<CodeSent> signIn(String email, String password) => _askForCode('v1/wallet/sign-in', email, password);

  Future<SignedIn> enterCode(String ticket, String code) async {
    final answer = await _send('POST', 'v1/wallet/session', body: {'ticket': ticket, 'code': code});
    return _read(
      () => (
        token: answer['token'] as String,
        idle: Duration(minutes: answer['idleMinutes'] as int),
        wallet: _wallet(answer['wallet'] as Map<String, dynamic>),
      ),
    );
  }

  /// Freezes the wallet of somebody who cannot sign in just now, because their phone is gone and their mail with it.
  Future<void> freezeWithoutSigningIn(String email, String password) =>
      _send('POST', 'v1/wallet/emergency-freeze', body: {'email': email, 'password': password});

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

  /// Has a passport and a visa checked.
  Future<void> sendPapers(String token, {required String passport, required String visa}) =>
      _send('POST', 'v1/wallet/papers', token: token, body: {'passportNumber': passport, 'visaNumber': visa});

  /// No money goes in or out from now on, and nobody is signed in any more: the token opens nothing.
  Future<void> freeze(String token) => _send('POST', 'v1/wallet/freeze', token: token);

  /// Lifts the freeze that was the person's own.
  Future<void> unfreeze(String token) => _send('POST', 'v1/wallet/unfreeze', token: token);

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

  Future<CodeSent> _askForCode(String path, String email, String password) async {
    final answer = await _send('POST', path, body: {'email': email, 'password': password});
    return _read(
      () => CodeSent(
        ticket: answer['ticket'] as String,
        sentTo: answer['sentTo'] as String,
        worksUntil: DateTime.parse(answer['expiresAt'] as String),
        testMail: switch (answer['testMail']) {
          {'subject': final String subject, 'text': final String text} => (subject: subject, text: text),
          _ => null,
        },
      ),
    );
  }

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

    if (status == 401 && token != null) {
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
    person: _person(fields['person'] as Map<String, dynamic>),
    balance: switch (fields['balances']) {
      [final Map<String, dynamic> only] => _amount(only),
      final other => throw FormatException('Not one balance', other),
    },
    mostItMayHold: _amount(fields['mostItMayHold'] as Map<String, dynamic>),
  );

  static Person _person(Map<String, dynamic> fields) {
    DateTime? at(String field) => fields[field] == null ? null : DateTime.parse(fields[field] as String);
    final (byStaff, byThemselves) = (at('frozenByUsAt'), at('frozenByYouAt'));
    final papers = switch (fields['status']) {
      'NoPapers' => Hurdle.noPapers,
      'UnderReview' => Hurdle.underReview,
      'NotAccepted' => Hurdle.notAccepted,
      'Approved' => null,
      'VisaOver' => Hurdle.visaOver,
      final status => throw FormatException('Unknown status', status),
    };
    return Person(
      email: fields['email'] as String,
      hurdle: byStaff != null
          ? Hurdle.frozenByStaff
          : byThemselves != null
          ? Hurdle.frozen
          : papers,
      passport: _ending(fields['passport'] as String?),
      visa: _ending(fields['visa'] as String?),
      name: fields['name'] as String?,
      visaUntil: at('visaUntil'),
      frozenAt: byStaff ?? byThemselves,
    );
  }

  /// The gateway writes the number of a passport or a visa as `XXXX0001`: it keeps only how it ends.
  static String? _ending(String? masked) => masked?.replaceFirst('XXXX', '');

  static Money _amount(Map<String, dynamic> fields) => Money.fromGateway(fields['asset'] as String, fields['amount'] as String);

  static Movement _movement(Map<String, dynamic> fields) => Movement(
    number: fields['number'] as int,
    kind: switch (fields['kind']) {
      'MoneyAdded' => MovementKind.added,
      'Payment' => MovementKind.paid,
      'SentBack' => MovementKind.sentBack,
      final kind => throw FormatException('Unknown movement', kind),
    },
    amount: _amount(fields),
    description: fields['description'] as String,
    at: DateTime.parse(fields['at'] as String),
  );
}
