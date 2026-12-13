// SHR-10 (ADR 0080): the print view of a guide, opened by the viewer's Print button with auto=1, prints itself once
// its images have loaded, and closes again afterwards when the browser lets it (a tab the button opened).
(function () {
  'use strict';

  if (new URLSearchParams(window.location.search).get('auto') !== '1') {
    return;
  }

  window.addEventListener('load', function () {
    window.addEventListener('afterprint', function () {
      window.close();
    });
    window.print();
  });
})();
