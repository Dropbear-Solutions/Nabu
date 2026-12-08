// SEC-08 (ADR 0037): the copy button next to a token or API key that is shown only once (Pages/Shared/_NewSecret).
(function ($) {
  'use strict';

  const t = window.nabu.t;

  $(document).on('click', '[data-copy-secret]', function () {
    const $field = $($(this).attr('data-copy-secret'));
    const $status = $(this).closest('[data-secret]').find('[data-copy-status]');
    const copied = function () { $status.text(t('Copied. Keep it somewhere safe.')); };
    const selectIt = function () {
      $field.trigger('focus').trigger('select');
      $status.text(t('The token is selected: copy it now.'));
    };

    if (navigator.clipboard && window.isSecureContext) {
      navigator.clipboard.writeText(String($field.val())).then(copied, selectIt);
    } else {
      selectIt();
    }
  });

  $(document).on('focus', '[data-secret] input[readonly]', function () {
    $(this).trigger('select');
  });
})(jQuery);
