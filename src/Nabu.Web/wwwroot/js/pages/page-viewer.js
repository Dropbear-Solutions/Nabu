// PAG-02 (ADR 0059): a YouTube or Vimeo video on a page loads only when the reader asks for it. Until then the page
// shows a button, and nothing is requested from the video's site.
(function ($) {
  'use strict';

  $('.page-video-frame').on('click', '.page-video-load', function () {
    const $frame = $(this).closest('.page-video-frame');
    const player = $frame.attr('data-player');
    const $iframe = $('<iframe></iframe>').attr({
      src: player + (player.indexOf('?') >= 0 ? '&' : '?') + 'autoplay=1',
      title: $(this).text(),
      allow: 'autoplay; fullscreen; picture-in-picture',
      allowfullscreen: '',
      referrerpolicy: 'strict-origin-when-cross-origin',
      loading: 'lazy'
    });
    $frame.empty().append($iframe);
    $iframe.trigger('focus');
  });
})(jQuery);
