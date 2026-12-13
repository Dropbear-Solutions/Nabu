// USR-08 (ADR 0035): the members page's Deactivate dialog. Each member's Deactivate button opens it; this fills in who
// is being deactivated and leaves them out of the people who can receive their content. The server checks everything
// again (the person, the receiver and the role rules), so the dialog only helps choose.
(function ($) {
  'use strict';

  $(function () {
    const $dialog = $('#deactivate-dialog');
    if (!$dialog.length) {
      return;
    }

    const $select = $('#deactivate-receiver');

    $dialog.on('show.bs.modal', function (event) {
      const $button = $(event.relatedTarget);
      const memberId = String($button.attr('data-member-id') || '');
      $('#deactivate-user-id').val(memberId);
      $('#deactivate-member-name').text($button.attr('data-member-name') || '');

      $select.find('option').each(function () {
        const isMember = this.value === memberId;
        this.hidden = isMember;
        this.disabled = isMember;
      });

      if ($select.find('option:selected').prop('disabled')) {
        $select.val($select.find('option:not(:disabled)').first().val() || '');
      }
    });

    $dialog.on('shown.bs.modal', function () {
      $select.trigger('focus');
    });

    // ADM-09: an Owner can also erase their data; the email address confirms it, as on the deactivated list.
    const $erase = $('#deactivate-erase');
    const $confirm = $('#deactivate-erase-confirm');
    function toggleErase() {
      const on = $erase.prop('checked');
      $confirm.prop('hidden', !on);
      $('#deactivate-confirm-email').prop('required', on);
    }

    $erase.on('change', toggleErase);
    $dialog.on('show.bs.modal', function () {
      $erase.prop('checked', false);
      $('#deactivate-confirm-email').val('');
      toggleErase();
    });
  });
})(jQuery);
