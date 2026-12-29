// The app draws everything that can be seen. This looks after what is around it on the page, which some people have read out to them.

// Once there is something to see, the app is no longer opening.
addEventListener('flutter-first-frame', () => document.getElementById('opening').remove(), { once: true });

// For password managers, Flutter keeps a second, hidden set of the fields somebody fills in. Nobody should come across it with a keyboard or
// a screen reader.
new MutationObserver(() => {
  for (const form of document.querySelectorAll('flt-text-editing-host form')) {
    form.setAttribute('aria-hidden', 'true');
    for (const field of form.querySelectorAll('input, textarea')) {
      field.tabIndex = -1;
    }
  }
}).observe(document.documentElement, { childList: true, subtree: true });
