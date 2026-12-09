// AI-02 to AI-05 (ADR 0062): AI suggestions in a panel beside the editor. Suggestions come from the API, and every
// text in them is inserted as text. Each shows its change word by word (<del> and <ins>, whose meaning screen readers
// are told too) and is accepted or rejected on its own. Accepting one saves the editor's pending changes first, then
// reloads the editor, which reopens this panel.
(function ($) {
  'use strict';

  const t = window.nabu.t;
  const $panel = $('#ai-panel');
  if ($panel.length === 0) {
    return;
  }

  const guideId = $panel.attr('data-guide-id');
  const base = '/api/v1/guides/' + guideId + '/ai/suggestions';
  const reopenKey = 'nabu.ai-panel.' + guideId;
  const panel = bootstrap.Offcanvas.getOrCreateInstance($panel[0]);
  const $list = $('#ai-list');
  const $message = $('#ai-message');
  const $announcer = $('#ai-announcer');
  let suggestions = [];
  let busy = false;

  function announce(text) {
    $announcer.text('');
    window.setTimeout(function () { $announcer.text(text); }, 50);
  }

  function problemText(xhr) {
    const problem = xhr && xhr.responseJSON;
    if (xhr && xhr.status === 429) {
      return t('Too many AI requests. Wait a few minutes and try again.');
    }

    return (problem && (problem.detail || problem.title)) || t('Something went wrong. Try again.');
  }

  function number(value) {
    return window.nabu.formatNumber(value);
  }

  function showMessage(text, kind) {
    if (!text) {
      $message.prop('hidden', true).text('');
      return;
    }

    $message.removeClass('alert-danger alert-info alert-success').addClass('alert-' + (kind || 'info')).text(text).prop('hidden', false);
  }

  function saved() {
    const editor = window.nabu.editor;
    return editor ? Promise.resolve(editor.flush()) : Promise.resolve();
  }

  function showStatus(status) {
    if (!status) {
      return;
    }

    const $usage = $('#ai-usage');
    $usage.text(t('{0} of {1} AI tokens used this month.', number(status.tokensUsed), number(status.tokenLimit)));
    $('#ai-off').prop('hidden', status.available);
    $('#ai-actions button').prop('disabled', !status.available || busy);
  }

  function kindLabel(s) {
    const step = s.stepNumber ? ' · ' + t('Step {0}', number(s.stepNumber)) : '';
    switch (s.kind) {
      case 'StepText':
        return t('Step text') + step;
      case 'ControlLabel':
        return t('Control name') + step;
      case 'Title':
        return t('Title');
      case 'Description':
        return t('Description');
      case 'Summary':
        return t('Summary, as a note at the top');
      case 'Prerequisite':
        return t('Before you start, as a note at the top');
      case 'Tip':
        return t('Tip') + (s.stepNumber ? ' · ' + t('after step {0}', number(s.stepNumber)) : '');
      case 'Warning':
        return t('Warning') + (s.stepNumber ? ' · ' + t('after step {0}', number(s.stepNumber)) : '');
      default:
        return s.kind;
    }
  }

  /** Words that stayed, went (<del>) and came (<ins>), each said for screen readers too. */
  function spans(list) {
    const $text = $('<span class="diff-text"></span>');
    list.forEach(function (span) {
      if (span.kind === 'Added') {
        $('<ins class="diff-added"></ins>')
          .append($('<span class="visually-hidden"></span>').text(t('added:') + ' '))
          .append(document.createTextNode(span.text))
          .appendTo($text);
      } else if (span.kind === 'Removed') {
        $('<del class="diff-removed"></del>')
          .append($('<span class="visually-hidden"></span>').text(t('removed:') + ' '))
          .append(document.createTextNode(span.text))
          .appendTo($text);
      } else {
        $text.append(document.createTextNode(span.text));
      }
    });
    return $text;
  }

  function render() {
    $list.empty().attr('aria-busy', 'false');
    $('#ai-empty').prop('hidden', suggestions.length > 0);
    $('#ai-reject-all').prop('hidden', suggestions.length < 2);
    suggestions.forEach(function (s) {
      const $item = $('<li class="card ai-suggestion"></li>').attr('data-id', s.id);
      const $body = $('<div class="card-body p-2 vstack gap-2"></div>').appendTo($item);
      $('<div class="small fw-semibold text-body-secondary"></div>').text(kindLabel(s)).appendTo($body);
      $('<div class="version-diff ai-diff"></div>').append(spans(s.diff)).appendTo($body);
      if (s.stale) {
        $('<div class="small text-warning-emphasis"></div>').text(t('What this would change has been edited since. Reject it and ask again.')).appendTo($body);
      }

      const $buttons = $('<div class="d-flex gap-2"></div>').appendTo($body);
      $('<button type="button" class="btn btn-sm btn-primary" data-action="accept"></button>')
        .text(t('Accept'))
        .prop('disabled', s.stale || busy)
        .appendTo($buttons);
      $('<button type="button" class="btn btn-sm btn-outline-secondary" data-action="reject"></button>')
        .text(t('Reject'))
        .prop('disabled', busy)
        .appendTo($buttons);
      $list.append($item);
    });
  }

  function load() {
    $list.attr('aria-busy', 'true');
    return window.nabu.api('GET', base)
      .done(function (result) {
        suggestions = result.suggestions || [];
        showStatus(result.status);
        render();
      })
      .fail(function (xhr) {
        $list.attr('aria-busy', 'false');
        showMessage(problemText(xhr), 'danger');
      });
  }

  function setBusy(value) {
    busy = value;
    $('#ai-progress').prop('hidden', !value);
    $('#ai-actions button, #ai-list button, #ai-reject-all').prop('disabled', value);
  }

  // ---- asking --------------------------------------------------------------------------------------------------------

  $('#ai-actions').on('click', 'button[data-ai-request]', function () {
    const kind = $(this).attr('data-ai-request');
    showMessage(null);
    setBusy(true);
    announce(t('Asking the AI…'));
    saved()
      .then(function () { return window.nabu.api('POST', base, { kind: kind }); })
      .then(function (result) {
        setBusy(false);
        const made = (result.suggestions || []).length;
        if (result.note) {
          showMessage(result.note, 'info');
        }

        announce(made === 1 ? t('1 new suggestion.') : t('{0} new suggestions.', number(made)));
        return load();
      }, function (xhr) {
        setBusy(false);
        showMessage(problemText(xhr), 'danger');
        announce(problemText(xhr));
        render();
      });
  });

  // ---- deciding ------------------------------------------------------------------------------------------------------

  $list.on('click', 'button[data-action]', function () {
    const id = $(this).closest('[data-id]').attr('data-id');
    const action = $(this).attr('data-action');
    showMessage(null);
    setBusy(true);
    const request = action === 'accept'
      ? saved().then(function () { return window.nabu.api('POST', base + '/' + id + '/accept'); })
      : window.nabu.api('POST', base + '/' + id + '/reject');
    request.then(function (result) {
      if (action === 'accept') {
        // The guide changed on the server: reload the editor with it, and come back to this panel.
        window.sessionStorage.setItem(reopenKey, JSON.stringify({ versionNumber: result && result.versionNumber }));
        window.location.reload();
        return;
      }

      setBusy(false);
      suggestions = suggestions.filter(function (s) { return s.id !== id; });
      render();
      announce(t('Suggestion rejected.'));
    }, function (xhr) {
      setBusy(false);
      showMessage(problemText(xhr), 'danger');
      load();
    });
  });

  $('#ai-reject-all').on('click', function () {
    setBusy(true);
    window.nabu.api('POST', base + '/reject-all')
      .done(function () {
        suggestions = [];
        announce(t('All suggestions rejected.'));
      })
      .fail(function (xhr) { showMessage(problemText(xhr), 'danger'); })
      .always(function () {
        setBusy(false);
        render();
      });
  });

  // ---- opening the panel ---------------------------------------------------------------------------------------------

  $('#open-ai').on('click', function () {
    ['comments-panel', 'review-panel', 'history-panel'].forEach(function (panelId) {
      const element = document.getElementById(panelId);
      const open = element && bootstrap.Offcanvas.getInstance(element);
      if (open) {
        open.hide();
      }
    });
    panel.toggle();
  });

  $panel.on('show.bs.offcanvas', load);
  showStatus({
    available: $('#ai-off').prop('hidden'),
    tokensUsed: Number($('#ai-usage').attr('data-used')),
    tokenLimit: Number($('#ai-usage').attr('data-limit'))
  });

  // After a reload for an accepted suggestion: reopen the panel and say what happened.
  const reopened = window.sessionStorage.getItem(reopenKey);
  if (reopened) {
    window.sessionStorage.removeItem(reopenKey);
    panel.show();
    let text = t('Suggestion accepted.');
    try {
      const result = JSON.parse(reopened);
      if (result.versionNumber) {
        text += ' ' + t('The guide as it was before is kept as version {0}.', number(result.versionNumber));
      }
    } catch (e) {
      // Nothing more to say.
    }

    showMessage(text, 'success');
    announce(text);
  }
})(jQuery);
