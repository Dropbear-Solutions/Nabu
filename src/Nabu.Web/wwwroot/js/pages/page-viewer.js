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

  // PAG-02 (ADR 0080): an uploaded video plays from a signed address that lasts about 15 minutes. If it has run out
  // when the reader seeks, ask the page's own address for a new one and carry on where the reader was.
  $('video[data-page-file]').on('error', function () {
    const video = this;
    const now = Date.now();
    if (now - (Number(video.dataset.retriedAt) || 0) < 60000) {
      return;
    }

    video.dataset.retriedAt = String(now);
    const at = video.currentTime;
    const playing = !video.paused;
    $(video).one('loadedmetadata', function () {
      video.currentTime = at;
      if (playing) {
        video.play().catch(function () { });
      }
    });
    video.src = video.dataset.pageFile;
    video.load();
  });
})(jQuery);
