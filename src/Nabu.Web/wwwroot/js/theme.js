// BRD-06 (ADR 0030): applies the colour mode before the page is painted. The server writes the person's choice in
// data-colour-mode; "system" follows the device's light or dark setting, also when it changes. Printing is light.
(function () {
  'use strict';

  const root = document.documentElement;
  const dark = window.matchMedia('(prefers-color-scheme: dark)');

  function apply() {
    const mode = root.dataset.colourMode || 'system';
    root.dataset.bsTheme = mode === 'dark' || (mode === 'system' && dark.matches) ? 'dark' : 'light';
  }

  apply();
  dark.addEventListener('change', apply);
  window.addEventListener('beforeprint', function () { root.dataset.bsTheme = 'light'; });
  window.addEventListener('afterprint', apply);
})();
