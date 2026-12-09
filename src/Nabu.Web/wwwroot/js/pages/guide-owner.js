// COL-05 (ADR 0041): "Transfer ownership" in a guide's share dialog (Pages/Guides/_ShareDialog.cshtml), for the guide's
// owner and workspace owners and admins. The owner's row in "People and teams" gets the button (access-editor.js tells
// when it is shown); the panel finds people who can own the guide (/api/v1/guides/{id}/owner/candidates) and gives it
// to the one chosen (POST /owner). The dialog says so, and the page reloads when it closes, because what the person may
// do with the guide has changed. ADR 0074: the same for a page, in the page's share dialog (data-url).
(function ($) {
  'use strict';

  const t = window.nabu.t;

  $(function () {
    const $dialog = $('#share-dialog');
    if (!$dialog.length || $dialog.attr('data-can-transfer') !== 'true') {
      return;
    }

    const base = $dialog.attr('data-url') + '/owner';
    const isPage = $dialog.attr('data-item-type') === 'Page';
    const $panel = $('#share-owner-panel');
    const $search = $('#share-owner-search');
    const $people = $('#share-owner-people');
    const $submit = $('#share-owner-submit');
    const $error = $('#share-error');
    let searchTimer = null;
    let searchSeq = 0;
    let $opener = null;
    let transferred = false;

    function showError(xhr) {
      const body = xhr && xhr.responseJSON;
      const errors = body && body.errors
        ? Object.keys(body.errors).map(function (key) { return body.errors[key][0]; }).filter(Boolean)
        : [];
      $error.text(errors[0] || (body && body.title) || t('Something went wrong. Try again.')).prop('hidden', false);
    }

    function find() {
      const seq = ++searchSeq;
      $submit.prop('disabled', true);
      window.nabu.api('GET', base + '/candidates?q=' + encodeURIComponent($.trim($search.val())))
        .done(function (people) {
          if (seq !== searchSeq) {
            return;
          }

          $people.empty();
          if (!people.length) {
            $('<p class="small text-body-secondary mb-0"></p>').text(isPage ? t('Nobody found who can own this page.') : t('Nobody found who can own this guide.')).appendTo($people);
            return;
          }

          people.forEach(function (person, index) {
            const id = 'share-owner-person-' + index;
            const $option = $('<div class="form-check"></div>').appendTo($people);
            $('<input class="form-check-input" type="radio" name="share-owner-person">').attr('id', id).val(person.userId).appendTo($option);
            $('<label class="form-check-label"></label>').attr('for', id)
              .text(person.email ? t('{0} ({1})', person.displayName, person.email) : person.displayName)
              .appendTo($option);
          });
        })
        .fail(showError);
    }

    function reset() {
      $panel.prop('hidden', true);
      if ($opener) {
        $opener.attr('aria-expanded', 'false');
      }

      $people.empty();
      $search.val('');
      $submit.prop('disabled', true);
    }

    $('#share-people').on('nabu:owner-shown', function (event, $row) {
      $opener = $('<button type="button" class="btn btn-sm btn-outline-secondary" id="share-owner-transfer"></button>')
        .text(t('Transfer ownership'))
        .attr('aria-controls', 'share-owner-panel')
        .attr('aria-expanded', 'false')
        .on('click', function () {
          $error.prop('hidden', true).text('');
          $panel.prop('hidden', false);
          $opener.attr('aria-expanded', 'true');
          $search.trigger('focus');
          find();
        });
      $row.append($opener);
    });

    $search.on('input', function () {
      window.clearTimeout(searchTimer);
      searchTimer = window.setTimeout(find, 250);
    });

    $people.on('change', 'input[type="radio"]', function () {
      $submit.prop('disabled', false);
    });

    $('#share-owner-cancel').on('click', function () {
      reset();
      if ($opener) {
        $opener.trigger('focus');
      }
    });

    $('#share-owner-form').on('submit', function (event) {
      event.preventDefault();
      const userId = $people.find('input[type="radio"]:checked').val();
      if (!userId) {
        return;
      }

      $error.prop('hidden', true).text('');
      $submit.prop('disabled', true);
      window.nabu.api('POST', base, { userId: userId })
        .done(function (result) {
          transferred = true;
          reset();
          if ($opener) {
            $opener.remove();
            $opener = null;
          }

          $('#share-people .share-owner .fw-medium').contents().filter(function () { return this.nodeType === 3; }).last()
            .replaceWith(document.createTextNode(result.owner.displayName));
          $('#share-status').text(isPage ? t('{0} is now the owner of this page.', result.owner.displayName) : t('{0} is now the owner of this guide.', result.owner.displayName));
          $dialog.find('[data-bs-dismiss="modal"]').last().trigger('focus');
        })
        .fail(function (xhr) {
          $submit.prop('disabled', false);
          showError(xhr);
        });
    });

    $dialog.on('show.bs.modal', reset).on('hidden.bs.modal', function () {
      if (transferred) {
        window.location.reload();
      }
    });
  });
})(jQuery);
