import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/test_people.dart';

void main() {
  test('Only addresses that nobody can have a mailbox at are taken', () {
    for (final address in [
      'maya@example.com',
      ' Maya.Lind+goa@Example.COM ',
      'maya@example.net',
      'maya@example.org',
      'maya@mail.example.com',
      'maya@mail.example',
      'maya@a.b.test',
    ]) {
      expect(isTestAddress(address), isTrue, reason: address);
    }
    for (final address in [
      '',
      'maya',
      '@example.com',
      'maya@',
      'maya@gmail.com',
      'maya@example.co',
      'maya@example.com.in',
      'maya@notexample.com',
      'maya@example.com@gmail.com',
      'maya@example',
      'maya@test',
      'maya@.test',
      'maya lind@example.com',
      'maya@example.com x@example.com',
      'maya@example.comma',
    ]) {
      expect(isTestAddress(address), isFalse, reason: address);
    }
  });

  test('A test number is read however it is typed, and nothing else is', () {
    expect(readTestPassport('TEST00001'), 'TEST00001');
    expect(readTestPassport(' test-000 01 '), 'TEST00001');
    expect(readTestVisa('visa 00030'), 'VISA00030');
    for (final typed in ['', 'TEST', 'TEST0001', 'TEST000001', 'TESTA0001', 'K1234567', 'VISA00030', 'XTEST00001', 'TEST00001X']) {
      expect(readTestPassport(typed), isNull, reason: typed);
    }
    for (final typed in ['', 'VISA', 'VISA0030', 'VISA000300', 'TEST00001', 'XVISA00030', 'VISA00030X']) {
      expect(readTestVisa(typed), isNull, reason: typed);
    }
  });

  test('Made-up papers are somebody’s about whom nothing is found, and seldom the same twice', () {
    final made = [for (var i = 0; i < 200; i++) makeUpPapers()];

    expect(made.every((papers) => RegExp(r'^TEST\d{4}1$').hasMatch(papers.passport) && papers.visa == 'VISA00030'), isTrue);
    expect({for (final papers in made) papers.passport}.length, greaterThan(150));
  });
}
