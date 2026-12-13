// LIB-01, LIB-02, LIB-05, LIB-06: the library searches as you type and filters as you choose. Without JavaScript the
// form still works as a normal GET form. LIB-07: the star on a guide marks it as a favourite.
(function ($) {
  'use strict';

  const t = window.nabu.t;

  $(function () {
    const $form = $('#library-search');
    const $results = $('#library-results');
    if (!$form.length || !$results.length) {
      return;
    }

    const path = $form.attr('action') || window.location.pathname;
    let timer = null;
    let request = null;
    let last = query();

    $form.find('[data-search-button]').addClass('visually-hidden');

    /** The form as a query string, leaving out empty and default values so addresses stay short. */
    function query() {
      return $.param($form.serializeArray().filter(function (field) {
        return field.value !== '' && !(field.name === 'sort' && field.value === 'newest');
      }));
    }

    /** Loads the results for the form as it is now; force reloads them even if nothing changed. */
    function load(force) {
      const current = query();
      if (current === last && !force) {
        return $.Deferred().resolve().promise();
      }

      last = current;
      const url = path + (current ? '?' + current : '');
      if (request) {
        request.abort();
      }

      $results.attr('aria-busy', 'true');
      request = $.ajax({ url: url, dataType: 'html' })
        .done(function (html) {
          const $fresh = $('<div></div>').append($.parseHTML(html)).find('#library-results');
          if ($fresh.length) {
            $results.html($fresh.html());
            window.history.replaceState(null, '', url);
            $(document).trigger('nabu:library-updated');
          }
        })
        .fail(function (xhr, status) {
          if (status !== 'abort') {
            window.location.assign(url);
          }
        })
        .always(function () {
          $results.removeAttr('aria-busy');
        });
      return request;
    }

    /** For other scripts (bulk actions, the folder tree): shows the results again after a change. */
    window.nabu.library = { refresh: function () { return load(true); } };

    const $q = $form.find('input[name="q"]');
    $q.on('input', function () {
      window.clearTimeout(timer);
      timer = window.setTimeout(load, 300);
    });

    // Someone who types while the page is still loading has changed the search before this script ran: the results
    // on the page are for the search it was sent with (the field's default value), so look for what is there now.
    if ($q.length && $q.val() !== $q.prop('defaultValue')) {
      last = null;
      load();
    }
    $form.find('select, input[type="date"]').on('change', function () { load(); });
    $form.on('submit', function (event) {
      event.preventDefault();
      window.clearTimeout(timer);
      load();
    });

    // LIB-07: favourites, of guides and (ADR 0074) of pages.
    $results.on('click', 'button[data-favourite], button[data-page-favourite]', function () {
      const $button = $(this);
      const on = $button.attr('aria-pressed') !== 'true';
      const url = $button.is('[data-page-favourite]')
        ? '/api/v1/pages/' + $button.data('page-favourite') + '/favourite'
        : '/api/v1/guides/' + $button.data('favourite') + '/favourite';
      $button.prop('disabled', true);
      window.nabu.api(on ? 'PUT' : 'DELETE', url)
        .done(function () {
          $button.attr('aria-pressed', on ? 'true' : 'false')
            .attr('title', on ? t('Remove from favourites') : t('Add to favourites'))
            .find('i').attr('class', on ? 'bi bi-star-fill' : 'bi bi-star');
          if (!on && $form.find('input[name="view"]').val() === 'favourites') {
            load(true);
          }
        })
        .fail(function () { window.nabu.toast(t('Something went wrong. Try again.'), { variant: 'danger' }); })
        .always(function () { $button.prop('disabled', false); });
    });
  });
})(jQuery);
