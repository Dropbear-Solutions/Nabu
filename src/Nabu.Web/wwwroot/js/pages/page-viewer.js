// PAG-02 (ADR 0059): a YouTube or Vimeo video on a page loads only when the reader asks for it. Until then the page
// shows a button, and nothing is requested from the video's site.
(function ($) {
  'use strict';

  const t = window.nabu.t;

  // LIB-07 for pages (ADR 0074): the reader's favourite.
  $('#page-favourite').on('click', function () {
    const $button = $(this);
    const on = $button.attr('aria-pressed') !== 'true';
    $button.prop('disabled', true);
    window.nabu.api(on ? 'PUT' : 'DELETE', '/api/v1/pages/' + $button.data('page-id') + '/favourite')
      .done(function () {
        $button.attr('aria-pressed', on ? 'true' : 'false')
          .attr('title', on ? t('Remove from favourites') : t('Add to favourites'))
          .find('i').attr('class', (on ? 'bi bi-star-fill' : 'bi bi-star') + ' me-1');
      })
      .fail(function () { window.nabu.toast(t('Something went wrong. Try again.'), { variant: 'danger' }); })
      .always(function () { $button.prop('disabled', false); });
  });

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
