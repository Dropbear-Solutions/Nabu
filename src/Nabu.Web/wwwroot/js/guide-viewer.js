// SHR-07 and SHR-10 (ADR 0060): a guide shown one step at a time, and printed whole whatever the mode. Without this
// script the step-by-step mode shows every step. ADR 0080: the Print button is a link to the print view the PDF is
// made from, which prints itself; a print button without one, and the browser's own print, print this page whole.
(function ($) {
  'use strict';

  $(document).on('click', '[data-print-guide]', function () {
    window.print();
  });

  // A printout has every step and every screenshot, also those not loaded yet or hidden by the step-by-step mode.
  window.addEventListener('beforeprint', function () {
    $('img[loading="lazy"]').attr('loading', 'eager');
    $('.guide.is-slideshow').addClass('is-printing').removeClass('is-slideshow');
  });

  window.addEventListener('afterprint', function () {
    $('.guide.is-printing').removeClass('is-printing').addClass('is-slideshow');
  });

  $('.guide[data-guide-mode="steps"]').each(function () {
    const $guide = $(this);
    const $controls = $guide.find('.guide-slideshow');
    const $blocks = $guide.find('.guide-section, .guide-step, .guide-callout');

    // The slides are the steps and callouts, in order; each shows under the heading of its section.
    const slides = [];
    let heading = null;
    $blocks.each(function () {
      const $block = $(this);
      if ($block.hasClass('guide-section')) {
        heading = $block;
      } else {
        slides.push({ $block: $block, $heading: heading });
      }
    });

    if (slides.length === 0 || $controls.length === 0) {
      return;
    }

    const format = $controls.attr('data-position');
    const $previous = $controls.find('[data-slide="previous"]');
    const $next = $controls.find('[data-slide="next"]');
    const $position = $controls.find('.guide-slideshow-position');
    let index = 0;

    // A step's address (#step-3) opens the slideshow at that step.
    const wanted = /^#(step-\d+)$/.exec(window.location.hash);
    if (wanted) {
      const at = slides.findIndex(function (slide) { return slide.$block.attr('id') === wanted[1]; });
      index = at >= 0 ? at : 0;
    }

    /**
     * Shows a slide; `remember` writes its address (#step-3) for a reader who moved to it. Not on load: the address
     * becomes the page's target, where Tab starts, and a keyboard user would land inside the guide past the skip link
     * and the navigation (A11Y-02).
     */
    function show(next, remember) {
      index = Math.max(0, Math.min(slides.length - 1, next));
      const slide = slides[index];
      $blocks.addClass('slide-hidden');
      slide.$block.removeClass('slide-hidden');
      if (slide.$heading) {
        slide.$heading.removeClass('slide-hidden');
      }

      $previous.prop('disabled', index === 0);
      $next.prop('disabled', index === slides.length - 1);
      $position.text(format.replace('{0}', String(index + 1)).replace('{1}', String(slides.length)));
      const id = slide.$block.attr('id');
      if (remember && id && window.history.replaceState) {
        window.history.replaceState(null, '', '#' + id);
      }
    }

    function move(by) {
      const had = document.activeElement;
      show(index + by, true);

      // A button that has just been disabled cannot keep the focus: the other one takes it.
      if (had && had.disabled) {
        (had === $previous[0] ? $next : $previous).trigger('focus');
      }
    }

    $guide.addClass('is-slideshow');
    $controls.prop('hidden', false);
    $previous.on('click', function () { move(-1); });
    $next.on('click', function () { move(1); });
    $(document).on('keydown', function (e) {
      if (e.altKey || e.ctrlKey || e.metaKey || $(e.target).closest('input, textarea, select, [contenteditable="true"], .modal').length) {
        return;
      }

      if (e.key === 'ArrowRight' || e.key === 'PageDown') {
        e.preventDefault();
        move(1);
      } else if (e.key === 'ArrowLeft' || e.key === 'PageUp') {
        e.preventDefault();
        move(-1);
      }
    });
    show(index, false);
  });
})(jQuery);
