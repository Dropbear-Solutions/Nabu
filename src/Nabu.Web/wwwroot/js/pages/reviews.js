// COL-04 (ADR 0058): reviews of a guide whose folder requires approvals, in a panel beside the editor. Where the guide
// stands comes from the API, and every text in it is inserted as text. A reviewer approves or asks for changes here;
// anyone who edits the guide sends it as it is for review, or withdraws the open review. When a review changes the
// guide's status, the editor is told, so its next save is no conflict. ADR 0074: the page editor uses the same panel
// (data-item-type="Page"), which then speaks of the page.
(function ($) {
  'use strict';

  const t = window.nabu.t;
  const $panel = $('#review-panel');
  if ($panel.length === 0) {
    return;
  }

  const base = $panel.attr('data-url');
  const isPage = $panel.attr('data-item-type') === 'Page';
  const panel = bootstrap.Offcanvas.getOrCreateInstance($panel[0]);
  const $announcer = $('#review-announcer');
  let state = null;
  let candidates = [];
  const chosen = new Set();
  let filterTimer = null;

  function announce(text) {
    $announcer.text('');
    window.setTimeout(function () { $announcer.text(text); }, 50);
  }

  function problemText(xhr) {
    const problem = xhr && xhr.responseJSON;
    return (problem && (problem.detail || problem.title)) || t('Something went wrong. Try again.');
  }

  function number(value) {
    return window.nabu.formatNumber(value);
  }

  function when(value) {
    return window.nabu.formatDateTime(value);
  }

  function saved() {
    const editor = window.nabu.editor;
    return editor ? Promise.resolve(editor.flush()) : Promise.resolve();
  }

  function guideChanged(result) {
    if (window.nabu.editor && window.nabu.editor.itemChanged && result) {
      window.nabu.editor.itemChanged({ rowVersion: result.rowVersion, status: result.status });
    }
  }

  const decisionNames = {
    Approved: function () { return t('Approved'); },
    ChangesRequested: function () { return t('Asked for changes'); }
  };

  // ---- where the guide stands --------------------------------------------------------------------------------------

  function render() {
    const required = state.requiredApprovals;
    if (isPage) {
      $('#review-policy').text(required === 1
        ? t('This page\'s folder requires 1 approval before readers get a change.')
        : t('This page\'s folder requires {0} approvals before readers get a change.', number(required)));
    } else {
      $('#review-policy').text(required === 1
        ? t('This guide\'s folder requires 1 approval before readers get a change.')
        : t('This guide\'s folder requires {0} approvals before readers get a change.', number(required)));
    }

    $('#review-published').text(state.publishedNumber
      ? t('Readers see version {0}, published {1}.', number(state.publishedNumber), when(state.publishedUtc))
      : (isPage ? t('Readers cannot see this page yet: no version of it has been approved.') : t('Readers cannot see this guide yet: no version of it has been approved.')));
    $('#review-compare-published')
      .text(t('Compare version {0} with the guide now', number(state.publishedNumber || 0)))
      .prop('hidden', !state.publishedNumber || !window.nabu.versions);

    const open = state.open;
    $('#review-open').prop('hidden', !open);
    $('#review-badge').prop('hidden', !open).text(open ? number(open.approvals) + '/' + number(open.requiredApprovals) : '');
    if (open) {
      $('#review-open-title').text(t('Version {0} in review', number(open.versionNumber)));
      $('#review-open-meta').text(t('Sent by {0} on {1}. {2} of {3} approvals.',
        open.requestedByName || t('someone'), when(open.requestedUtc), number(open.approvals), number(open.requiredApprovals)));
      $('#review-open-message').text(open.message || '').prop('hidden', !open.message);
      const $reviewers = $('#review-reviewers').empty();
      open.reviewers.forEach(function (reviewer) {
        const $item = $('<li class="d-flex flex-wrap align-items-center gap-2"></li>');
        $('<span class="fw-semibold"></span>').text(reviewer.name).appendTo($item);
        const decision = reviewer.decision ? decisionNames[reviewer.decision]() : t('Not decided yet');
        $('<span class="badge"></span>')
          .addClass(reviewer.decision === 'Approved' ? 'text-bg-success' : reviewer.decision === 'ChangesRequested' ? 'text-bg-danger' : 'text-bg-secondary')
          .text(decision)
          .appendTo($item);
        if (reviewer.comment) {
          $('<div class="w-100 small text-break"></div>').text(reviewer.comment).appendTo($item);
        }

        $reviewers.append($item);
      });
      $('#review-compare').text(state.publishedNumber
        ? t('Compare with version {0}, which readers see', number(state.publishedNumber))
        : t('See what changed since version {0}', number(open.versionNumber)))
        .prop('hidden', !state.publishedNumber || !window.nabu.versions);
      $('#review-decision').prop('hidden', !open.youReview);
    }

    const last = state.lastClosed;
    $('#review-last').prop('hidden', !last || Boolean(open));
    if (last) {
      const closedBy = last.reviewers.find(function (r) { return r.decision === 'ChangesRequested'; });
      const texts = {
        Approved: function () { return t('Version {0} was approved and published {1}.', number(last.versionNumber), when(last.closedUtc)); },
        ChangesRequested: function () { return t('{0} asked for changes to version {1}.', closedBy ? closedBy.name : t('A reviewer'), number(last.versionNumber)); },
        Withdrawn: function () { return t('The review of version {0} was withdrawn.', number(last.versionNumber)); },
        Superseded: function () { return t('Version {0} was replaced by a newer version sent for review.', number(last.versionNumber)); }
      };
      $('#review-last-text').text((texts[last.state] || texts.Withdrawn)());
      const $comments = $('#review-last-comments').empty();
      last.reviewers.filter(function (r) { return r.comment; }).forEach(function (r) {
        $('<li class="text-break"></li>').text(r.name + ': ' + r.comment).appendTo($comments);
      });
    }

    $('#review-request-title').text(open ? t('Send again for review') : t('Send for review'));
    let help;
    if (open) {
      help = t('This replaces the open review: its approvals were for version {0}.', number(open.versionNumber));
    } else if (isPage) {
      help = required === 1
        ? t('Choose at least 1 reviewer. They see the page as it is now.')
        : t('Choose at least {0} reviewers. They see the page as it is now.', number(required));
    } else {
      help = required === 1
        ? t('Choose at least 1 reviewer. They see the guide as it is now, with what is blurred drawn in.')
        : t('Choose at least {0} reviewers. They see the guide as it is now, with what is blurred drawn in.', number(required));
    }

    $('#review-request-help').text(help);
  }

  function load() {
    return window.nabu.api('GET', base + '/current')
      .done(function (result) {
        state = result;
        render();
        guideChanged({ status: result.status });
      })
      .fail(function (xhr) { announce(problemText(xhr)); });
  }

  // ---- choosing reviewers --------------------------------------------------------------------------------------------

  function renderCandidates() {
    const $options = $('#reviewer-options').empty().attr('aria-busy', 'false');
    if (candidates.length === 0) {
      $('<p class="small text-body-secondary mb-0"></p>').text(isPage ? t('Nobody else who can edit this page matches.') : t('Nobody else who can edit this guide matches.')).appendTo($options);
      return;
    }

    candidates.forEach(function (person) {
      const id = 'reviewer-' + person.id;
      const $check = $('<div class="form-check"></div>');
      $('<input type="checkbox" class="form-check-input" />').attr({ id: id, value: person.id }).prop('checked', chosen.has(person.id)).appendTo($check);
      $('<label class="form-check-label"></label>').attr('for', id).text(person.email ? person.name + ' (' + person.email + ')' : person.name).appendTo($check);
      $options.append($check);
    });
  }

  function loadCandidates(query) {
    $('#reviewer-options').attr('aria-busy', 'true');
    return window.nabu.api('GET', base + '/candidates?q=' + encodeURIComponent(query || ''))
      .done(function (list) {
        candidates = list;
        renderCandidates();
      });
  }

  $('#reviewer-filter').on('input', function () {
    const query = this.value;
    clearTimeout(filterTimer);
    filterTimer = setTimeout(function () { loadCandidates(query); }, 250);
  });

  $('#reviewer-options').on('change', 'input[type="checkbox"]', function () {
    if (this.checked) {
      chosen.add(this.value);
    } else {
      chosen.delete(this.value);
    }
  });

  // ---- commands --------------------------------------------------------------------------------------------------

  $('#review-request').on('submit', function (e) {
    e.preventDefault();
    const $error = $('#review-request-error').prop('hidden', true);
    const $button = $('#review-send').prop('disabled', true);
    saved()
      .then(function () {
        return window.nabu.api('POST', base, { reviewerIds: Array.from(chosen), message: $('#review-message').val() });
      })
      .then(function (result) {
        guideChanged(result);
        chosen.clear();
        $('#review-message').val('');
        announce(isPage ? t('The page was sent for review.') : t('The guide was sent for review.'));
        renderCandidates();
        return load();
      }, function (xhr) {
        $error.text(problemText(xhr)).prop('hidden', false);
      })
      .finally(function () { $button.prop('disabled', false); });
  });

  // COL-04: asking for changes needs a comment saying what should change; approving does not. The field is marked
  // invalid (and the API's answer shown under it) rather than the request being sent without one.
  function commentInvalid(text) {
    $('#review-comment').addClass('is-invalid').attr('aria-invalid', 'true').trigger('focus');
    $('#review-comment-feedback').text(text);
  }

  function commentValid() {
    $('#review-comment').removeClass('is-invalid').removeAttr('aria-invalid');
    $('#review-comment-feedback').text('');
  }

  $('#review-comment').on('input', commentValid);

  $('#review-decision').on('click', '[data-decision]', function () {
    const action = $(this).attr('data-decision');
    const comment = $('#review-comment').val();
    commentValid();
    if (action === 'request-changes' && !comment.trim()) {
      commentInvalid(t('Say what should change before you ask for changes.'));
      return;
    }

    const $buttons = $('#review-decision button').prop('disabled', true);
    window.nabu.api('POST', base + '/' + state.open.id + '/' + action, { comment: comment })
      .done(function (result) {
        guideChanged(result);
        $('#review-comment').val('');
        announce(result.published
          ? t('Approved. Readers now see version {0}.', number(state.open.versionNumber))
          : action === 'approve' ? t('Approved.') : t('You asked for changes.'));
        load();
      })
      .fail(function (xhr) {
        const problem = xhr && xhr.responseJSON;
        if (xhr && xhr.status === 400 && problem && problem.errors && problem.errors.comment) {
          commentInvalid(problemText(xhr));
          return;
        }

        announce(problemText(xhr));
        window.nabu.toast(problemText(xhr));
      })
      .always(function () { $buttons.prop('disabled', false); });
  });

  $('#review-withdraw').on('click', function () {
    window.nabu.api('POST', base + '/' + state.open.id + '/withdraw')
      .done(function (result) {
        guideChanged(result);
        announce(t('The review was withdrawn.'));
        load();
      })
      .fail(function (xhr) { window.nabu.toast(problemText(xhr)); });
  });

  $('#review-compare').on('click', function () {
    if (window.nabu.versions && state.open && state.publishedNumber) {
      window.nabu.versions.compare(state.publishedNumber, state.open.versionNumber);
    }
  });

  $('#review-compare-published').on('click', function () {
    if (window.nabu.versions && state.publishedNumber) {
      window.nabu.versions.compare(state.publishedNumber, null);
    }
  });

  // ---- opening the panel -------------------------------------------------------------------------------------------

  $('#open-review').on('click', function () {
    ['comments-panel', 'history-panel', 'ai-panel'].forEach(function (id) {
      const element = document.getElementById(id);
      const open = element && bootstrap.Offcanvas.getInstance(element);
      if (open) {
        open.hide();
      }
    });
    panel.toggle();
  });

  $panel.on('show.bs.offcanvas', function () {
    load();
    loadCandidates($('#reviewer-filter').val());
  });

  // A notification about a review opens the editor at #review.
  load();
  if (window.location.hash === '#review') {
    panel.show();
  }
})(jQuery);
