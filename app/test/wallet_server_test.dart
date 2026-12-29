import 'package:flutter_test/flutter_test.dart';
import 'package:wallet_app/data/wallet_server.dart';

void main() {
  Uri find(String configured, {bool inBrowser = false, String page = 'https://pay.example.com/wallet/?a=b#c'}) =>
      walletServer(configured: configured, inBrowser: inBrowser, page: Uri.parse(page));

  test('In a browser the gateway is where the page came from', () {
    expect('${find('', inBrowser: true)}', 'https://pay.example.com/');
    expect('${find('', inBrowser: true, page: 'http://localhost:5080/wallet/')}', 'http://localhost:5080/');
  });

  test('Anywhere else it is this computer, unless the app was built for another address', () {
    expect('${find('')}', 'http://127.0.0.1:5080/');
    expect('${find('https://pay.example.com')}', 'https://pay.example.com/');
    expect('${find('https://pay.example.com:8443/')}', 'https://pay.example.com:8443/');
    expect('${find('http://localhost:5080')}', 'http://localhost:5080/');
    expect('${find('http://127.0.1.1')}', 'http://127.0.1.1/');
    expect('${find('http://[::1]:5080')}', 'http://[::1]:5080/');
    expect('${find('https://pay.example.com', inBrowser: true, page: 'https://elsewhere.example/')}', 'https://pay.example.com/');
  });

  test('What opens a wallet never leaves this computer unencrypted', () {
    for (final address in [
      'http://pay.example.com',
      'http://192.168.1.10:5080',
      'http://127.0.0.1.example.com',
      'http://localhost.example.com',
    ]) {
      expect(() => find(address), throwsArgumentError, reason: address);
    }
    expect(() => find('', inBrowser: true, page: 'http://pay.example.com/wallet/'), throwsArgumentError);
  });

  test('Anything but a plain address is refused', () {
    for (final address in [
      'pay.example.com',
      '//pay.example.com',
      '/wallet',
      'ftp://pay.example.com',
      'ftp://localhost',
      'https://',
      'https://me@pay.example.com',
      'https://pay.example.com/api',
      'https://pay.example.com?a=b',
      'https://pay.example.com#a',
      'not an address',
    ]) {
      expect(() => find(address), throwsArgumentError, reason: address);
    }
  });
}
