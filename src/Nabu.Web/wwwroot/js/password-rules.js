// SEC-17: client-side check of the password policy. Mirrors Nabu.Core.Accounts.PasswordRules.Unmet (which mirrors
// ASP.NET Identity's PasswordValidator); the server always checks again.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};

  /** Returns the names of the rules the password does not meet, e.g. ['Length', 'Digit']. */
  function unmet(rules, password) {
    const value = password || '';
    const result = [];
    if (/^\s*$/.test(value) || value.length < rules.requiredLength) {
      result.push('Length');
    }
    if (rules.requiredUniqueChars >= 1 && new Set(value.split('')).size < rules.requiredUniqueChars) {
      result.push('UniqueChars');
    }
    if (rules.requireLowercase && !/[a-z]/.test(value)) {
      result.push('Lowercase');
    }
    if (rules.requireUppercase && !/[A-Z]/.test(value)) {
      result.push('Uppercase');
    }
    if (rules.requireDigit && !/[0-9]/.test(value)) {
      result.push('Digit');
    }
    if (rules.requireNonAlphanumeric && /^[A-Za-z0-9]*$/.test(value)) {
      result.push('NonAlphanumeric');
    }
    return result;
  }

  window.nabu.passwordRules = { unmet: unmet };

  $(function () {
    $('[data-password-rules]').each(function () {
      const $list = $(this);
      const rules = $list.data('passwordRules');
      const $form = $list.closest('form');
      const $password = $form.find('[data-password-input]');
      const $confirm = $form.find('[data-password-confirm]');

      function update() {
        const missing = unmet(rules, $password.val());
        $list.children('li').each(function () {
          const $item = $(this);
          $item.toggleClass('met', missing.indexOf(String($item.data('rule'))) < 0);
        });
        return missing;
      }

      $password.on('input', update);
      $form.on('submit', function (event) {
        const missing = update();
        const passwordOk = missing.length === 0;
        const confirmOk = $confirm.length === 0 || $confirm.val() === $password.val();
        $password.toggleClass('is-invalid', !passwordOk).attr('aria-invalid', String(!passwordOk));
        $confirm.toggleClass('is-invalid', !confirmOk).attr('aria-invalid', String(!confirmOk));
        if (!passwordOk || !confirmOk) {
          event.preventDefault();
          (passwordOk ? $confirm : $password).trigger('focus');
        }
      });
      update();
    });
  });
})(jQuery);
