// PRV-05 and PRV-07 (ADR 0042, ADR 0043): the workspace's redaction page. The confirmation that keeping no original
// deletes the originals kept now shows only when "Keep no original" is chosen, and must then be ticked (the server
// checks it again). The tester asks the API what would be masked and shows it without reloading the page; every piece
// of the sample is set as text, never as markup.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};
  const t = window.nabu.t;

  $(function () {
    const $confirm = $('#delete-originals-confirm');
    if ($confirm.length) {
      const $box = $('#delete-originals');
      const $policies = $('input[name="Originals.OriginalsPolicy"]');
      const keepNone = $('#originals-keep-none').val();
      const update = function () {
        const asked = $policies.filter(':checked').val() === keepNone;
        $confirm.prop('hidden', !asked);
        $box.prop('required', asked);
      };
      $policies.on('change', update);
      update();
    }

    const $form = $('#tester-form');
    if (!$form.length) {
      return;
    }

    const $result = $('#tester-result');
    const $button = $form.find('button[type="submit"]');
    const fields = {
      sample: { $input: $('#tester-sample'), $error: $('#tester-sample-error') },
      pattern: { $input: $('#tester-pattern'), $error: $('#tester-pattern-error') }
    };

    function showErrors(errors) {
      Object.keys(fields).forEach(function (name) {
        const messages = (errors && errors[name]) || [];
        fields[name].$input.toggleClass('is-invalid', messages.length > 0);
        fields[name].$error.text(messages.length > 0 ? messages[0] : '');
      });
    }

    function summary(matches) {
      if (matches === 0) {
        return t('Nothing in this text would be masked.');
      }

      return matches === 1 ? t('1 match would be masked.') : t('{0} matches would be masked.', window.nabu.formatNumber(matches));
    }

    function render(result) {
      const $output = $('<div class="mt-3" id="tester-output"></div>');
      if (result.redactionOff) {
        $('<div class="alert alert-secondary"></div>').text(t('Automatic redaction is off, so nothing would be masked.')).appendTo($output);
      }

      $('<p class="mb-2" id="tester-summary"></p>').text(summary(result.matches)).appendTo($output);
      const $highlighted = $('<div class="redaction-sample border rounded p-2 font-monospace" id="tester-highlighted"></div>').appendTo($output);
      result.segments.forEach(function (segment) {
        if (!segment.kind) {
          $highlighted.append(document.createTextNode(segment.text));
          return;
        }

        $('<mark class="redaction-match"></mark>').attr({ title: segment.label, 'data-kind': segment.kind }).text(segment.text).appendTo($highlighted);
        $('<span class="visually-hidden"></span>').text(' (' + segment.label + ')').appendTo($highlighted);
      });

      const $masked = $('<p class="small mt-2 mb-0"></p>').appendTo($output);
      $('<span class="text-body-secondary"></span>').text(t('In step text:')).appendTo($masked);
      $masked.append(document.createTextNode(' '));
      $('<span class="redaction-sample font-monospace" id="tester-masked"></span>').text(result.masked).appendTo($masked);
      result.timedOut.forEach(function (timeout) {
        $('<div class="alert alert-warning mt-2 mb-0 tester-timeout"></div>')
          .text(t('{0} ran out of time on this text, so it found nothing. What runs out of time masks nothing: make the pattern simpler.', timeout.label))
          .appendTo($output);
      });
      $result.empty().append($output);
    }

    $form.on('submit', function (event) {
      event.preventDefault();
      showErrors(null);
      $button.prop('disabled', true);
      const pattern = fields.pattern.$input.val();
      window.nabu.api('POST', '/api/v1/workspace/redaction/test', { sample: fields.sample.$input.val(), pattern: pattern ? pattern : null })
        .done(render)
        .fail(function (xhr) {
          $result.empty();
          if (xhr.status === 400 && xhr.responseJSON && xhr.responseJSON.errors) {
            showErrors(xhr.responseJSON.errors);
            return;
          }

          $('<div class="alert alert-danger mt-3" role="alert"></div>').text(t('The text could not be tested. Try again.')).appendTo($result);
        })
        .always(function () {
          $button.prop('disabled', false);
        });
    });
  });
})(jQuery);
