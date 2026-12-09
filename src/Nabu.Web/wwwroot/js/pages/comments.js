// COL-01 to COL-03 (ADR 0040): the comments panel of a guide (viewer and editor). Threads come from the API; the
// comment HTML in them is sanitised on the server, and everything else is inserted as text. COL-02: typing @ and a name
// offers people to mention; a chosen person is written "@Name" in the box and sent as @[Name](user:{id}). ADR 0074: a
// page's viewer has the same panel (data-item-type="Page"), which then speaks of the page and has no step buttons.
(function ($) {
  'use strict';

  const t = window.nabu.t;
  const $panel = $('#comments-panel');
  if ($panel.length === 0) {
    return;
  }

  const canComment = $panel.attr('data-can-comment') === 'true';
  const base = $panel.attr('data-url');
  const isPage = $panel.attr('data-item-type') === 'Page';
  const offcanvas = bootstrap.Offcanvas.getOrCreateInstance($panel[0]);

  // A11Y-02: when the panel has slid in, Bootstrap moves the focus to it. Someone who has already clicked into a box of
  // the panel and is typing keeps their place: the focus goes back to where it was.
  let focusedInPanel = null;
  $panel.on('focusin', function (event) {
    if (event.target !== $panel[0]) {
      focusedInPanel = event.target;
    }
  });
  $panel.on('show.bs.offcanvas', function () { focusedInPanel = null; });
  $panel.on('shown.bs.offcanvas', function () {
    if (focusedInPanel && document.activeElement === $panel[0] && $.contains($panel[0], focusedInPanel)) {
      focusedInPanel.focus({ preventScroll: true });
    }
  });
  const $threads = $('#comment-threads');
  const $notice = $('#comments-notice');
  const $announcer = $('#comments-announcer');
  let status = 'open';
  let stepFilter = null;
  let focusComment = null;

  function announce(text) {
    $announcer.text('');
    window.setTimeout(function () { $announcer.text(text); }, 50);
  }

  function problemText(xhr) {
    return (xhr && xhr.responseJSON && xhr.responseJSON.title) || t('Something went wrong. Try again.');
  }

  /** The number a step has on this page, if the page shows it (the viewer). */
  function stepNumber(stepId) {
    const element = document.querySelector('.guide-step[data-step-id="' + stepId + '"]');
    return element ? element.id.replace('step-', '') : null;
  }

  function stepLabel(stepId) {
    const number = stepNumber(stepId);
    return number ? t('On step {0}', number) : t('On a step');
  }

  // ---- @mentions -------------------------------------------------------------------------------------------------

  let menuCount = 0;

  /** Makes a textarea offer people when "@name" is typed; returns helpers to read and fill it. */
  function mentionInput($input) {
    const mentions = [];
    const id = 'mention-menu-' + (++menuCount);
    const $menu = $('<ul class="mention-menu list-group shadow-sm" role="listbox"></ul>').attr('id', id).attr('aria-label', t('People to mention')).hide();
    $input.after($menu).attr({ role: 'combobox', 'aria-autocomplete': 'list', 'aria-controls': id, 'aria-expanded': 'false' });
    let timer = null;
    let request = null;
    let active = -1;
    let items = [];

    function close() {
      $menu.hide().empty();
      $input.attr('aria-expanded', 'false').removeAttr('aria-activedescendant');
      items = [];
      active = -1;
    }

    function query() {
      const before = $input.val().slice(0, $input[0].selectionStart);
      const match = /(^|\s)@([^\s@[\]()]{1,40})$/.exec(before);
      return match ? match[2] : null;
    }

    function highlight(index) {
      active = index;
      $menu.children().removeClass('active').attr('aria-selected', 'false');
      if (index >= 0) {
        const $item = $menu.children().eq(index).addClass('active').attr('aria-selected', 'true');
        $input.attr('aria-activedescendant', $item.attr('id'));
      }
    }

    function choose(candidate) {
      const element = $input[0];
      const caret = element.selectionStart;
      const text = $input.val();
      const before = text.slice(0, caret).replace(/@([^\s@[\]()]{1,40})$/, '@' + candidate.displayName + ' ');
      $input.val(before + text.slice(caret));
      element.selectionStart = element.selectionEnd = before.length;
      if (!mentions.some(function (m) { return m.id === candidate.userId; })) {
        mentions.push({ id: candidate.userId, name: candidate.displayName });
      }
      if (!candidate.canSee) {
        announce(isPage
          ? t('{0} can\'t see this page. A mention doesn\'t give access.', candidate.displayName)
          : t('{0} can\'t see this guide. A mention doesn\'t give access.', candidate.displayName));
      }
      close();
      $input.trigger('focus');
    }

    function show(candidates) {
      $menu.empty();
      items = candidates;
      if (candidates.length === 0) {
        close();
        return;
      }
      candidates.forEach(function (candidate, index) {
        const $item = $('<li class="list-group-item list-group-item-action py-1" role="option" aria-selected="false"></li>')
          .attr('id', id + '-' + index);
        $('<span class="fw-semibold"></span>').text(candidate.displayName).appendTo($item);
        $('<span class="small text-body-secondary ms-2"></span>').text(candidate.email).appendTo($item);
        if (!candidate.canSee) {
          $('<div class="small text-warning-emphasis"></div>').text(isPage ? t('Can\'t see this page: won\'t be notified') : t('Can\'t see this guide: won\'t be notified')).appendTo($item);
        }
        $item.on('mousedown', function (event) {
          event.preventDefault();
          choose(candidate);
        });
        $menu.append($item);
      });
      $menu.show();
      $input.attr('aria-expanded', 'true');
      highlight(0);
    }

    $input.on('input', function () {
      const text = query();
      window.clearTimeout(timer);
      if (!text) {
        close();
        return;
      }
      timer = window.setTimeout(function () {
        if (request) {
          request.abort();
        }
        request = $.getJSON(base + '/mention-candidates', { q: text }).done(function (candidates) {
          if (query() === text) {
            show(candidates);
          }
        });
      }, 200);
    });

    $input.on('keydown', function (event) {
      if (items.length === 0) {
        return;
      }
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        event.preventDefault();
        highlight((active + (event.key === 'ArrowDown' ? 1 : items.length - 1)) % items.length);
      } else if (event.key === 'Enter' || event.key === 'Tab') {
        event.preventDefault();
        choose(items[Math.max(0, active)]);
      } else if (event.key === 'Escape') {
        event.preventDefault();
        close();
      }
    });

    // A click on a suggestion blurs the box first; the menu closes only if the focus has really gone elsewhere.
    $input.on('blur', function () {
      window.setTimeout(function () {
        if (document.activeElement !== $input[0]) {
          close();
        }
      }, 150);
    });

    function escape(text) {
      return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    }

    return {
      /** The box's text with each chosen "@Name" written as a mention. */
      source: function () {
        let text = $input.val();
        mentions.slice().sort(function (a, b) { return b.name.length - a.name.length; }).forEach(function (m) {
          const pattern = new RegExp('(^|[^\\w[])@' + escape(m.name) + '(?![\\w])', 'g');
          text = text.replace(pattern, function (all, lead) { return lead + '@[' + m.name + '](user:' + m.id + ')'; });
        });
        return text;
      },
      /** Fills the box with a comment's source, showing its mentions as "@Name". */
      fill: function (source) {
        mentions.length = 0;
        $input.val((source || '').replace(/@\[([^\]\n]{1,100})\]\(user:([0-9a-fA-F-]{36})\)/g, function (all, name, userId) {
          if (!mentions.some(function (m) { return m.id === userId; })) {
            mentions.push({ id: userId, name: name });
          }
          return '@' + name;
        }));
      },
      reset: function () {
        mentions.length = 0;
        $input.val('');
        close();
      }
    };
  }

  /** COL-02: tells the author who was mentioned but cannot see the guide. */
  function warnNotNotified(saved) {
    const names = (saved.notNotified || []).map(function (p) { return p.displayName; });
    if (names.length === 0) {
      $notice.attr('hidden', true).empty();
      return;
    }
    $notice.text(isPage
      ? t('{0} can\'t see this page, so they were not notified. A mention doesn\'t give access: share the page with them if they should see it.', names.join(', '))
      : t('{0} can\'t see this guide, so they were not notified. A mention doesn\'t give access: share the guide with them if they should see it.', names.join(', ')))
      .removeAttr('hidden');
  }

  // ---- Rendering ---------------------------------------------------------------------------------------------------

  function renderComment(comment, isReply) {
    const $comment = $('<div class="comment" tabindex="-1"></div>').attr('id', 'comment-' + comment.id).toggleClass('comment-reply', isReply);
    const $head = $('<div class="d-flex flex-wrap align-items-baseline gap-2 small mb-1"></div>').appendTo($comment);
    $('<span class="fw-semibold"></span>').text(comment.author.displayName).appendTo($head);
    $('<time class="text-body-secondary"></time>').attr('datetime', comment.createdUtc).text(window.nabu.formatDateTime(comment.createdUtc)).appendTo($head);
    if (comment.editedUtc && !comment.deleted) {
      $('<span class="text-body-secondary"></span>').text(t('(edited)')).appendTo($head);
    }
    if (comment.deleted) {
      $('<p class="fst-italic text-body-secondary mb-1"></p>').text(t('This comment was deleted.')).appendTo($comment);
      return $comment;
    }

    // Sanitised on the server with an allow-list (ADR 0040).
    $('<div class="comment-body text-break"></div>').html(comment.html).appendTo($comment);
    if (comment.canEdit || comment.canDelete) {
      const $actions = $('<div class="comment-actions d-flex gap-2 small"></div>').appendTo($comment);
      if (comment.canEdit) {
        $('<button type="button" class="btn btn-link btn-sm p-0"></button>').text(t('Edit')).on('click', function () { edit($comment, comment); }).appendTo($actions);
      }
      if (comment.canDelete) {
        $('<button type="button" class="btn btn-link btn-sm p-0 link-danger"></button>').text(t('Delete')).on('click', function () { remove(comment); }).appendTo($actions);
      }
    }
    return $comment;
  }

  function renderThread(thread) {
    const $thread = $('<article class="comment-thread card"></article>').attr('id', 'thread-' + thread.first.id).toggleClass('is-resolved', thread.resolved);
    const $body = $('<div class="card-body p-3 vstack gap-2"></div>').appendTo($thread);
    if (thread.first.stepId) {
      const number = stepNumber(thread.first.stepId);
      const $step = number
        ? $('<a class="small link-secondary"></a>').attr('href', '#step-' + number).on('click', function () { if (window.innerWidth < 992) { offcanvas.hide(); } })
        : $('<span class="small text-body-secondary"></span>');
      $step.text(stepLabel(thread.first.stepId)).prependTo($body);
    }
    $body.append(renderComment(thread.first, false));
    thread.replies.forEach(function (reply) { $body.append(renderComment(reply, true)); });
    if (thread.resolved) {
      $('<p class="small text-success-emphasis mb-0"></p>')
        .text(thread.resolvedBy ? t('Resolved by {0}', thread.resolvedBy.displayName) : t('Resolved'))
        .appendTo($body);
    }
    if (canComment) {
      const $footer = $('<div class="d-flex gap-2"></div>').appendTo($body);
      const $reply = $('<button type="button" class="btn btn-sm btn-outline-secondary"></button>').text(t('Reply')).appendTo($footer);
      $('<button type="button" class="btn btn-sm btn-outline-secondary"></button>')
        .text(thread.resolved ? t('Reopen') : t('Resolve'))
        .on('click', function () { setResolved(thread.first.id, !thread.resolved); })
        .appendTo($footer);
      $reply.on('click', function () {
        $reply.prop('disabled', true);
        const $form = $('<form class="comment-reply-form" novalidate></form>').appendTo($body);
        const inputId = 'reply-' + thread.first.id;
        $('<label class="visually-hidden"></label>').attr('for', inputId).text(t('Reply')).appendTo($form);
        const $input = $('<textarea class="form-control form-control-sm" rows="2" maxlength="5000" required></textarea>').attr('id', inputId).appendTo($('<div class="position-relative"></div>').appendTo($form));
        const mention = mentionInput($input);
        const $buttons = $('<div class="d-flex justify-content-end gap-2 mt-2"></div>').appendTo($form);
        $('<button type="button" class="btn btn-sm btn-outline-secondary"></button>').text(t('Cancel')).on('click', function () { $form.remove(); $reply.prop('disabled', false); }).appendTo($buttons);
        $('<button type="submit" class="btn btn-sm btn-primary"></button>').text(t('Reply')).appendTo($buttons);
        $form.on('submit', function (event) {
          event.preventDefault();
          add({ body: mention.source(), threadId: thread.first.id }, $form, function () { $reply.prop('disabled', false); });
        });
        $input.trigger('focus');
      });
    }
    return $thread;
  }

  function render(list) {
    $('#comment-open-count').text(window.nabu.formatNumber(list.openCount));
    $('#comment-resolved-count').text(window.nabu.formatNumber(list.resolvedCount));
    $threads.empty();
    list.threads.forEach(function (thread) { $threads.append(renderThread(thread)); });
    $('#comments-empty').prop('hidden', list.threads.length > 0);
    if (focusComment) {
      const element = document.getElementById('comment-' + focusComment);
      focusComment = null;
      if (element) {
        element.classList.add('is-target');
        element.scrollIntoView({ block: 'center' });
        element.focus({ preventScroll: true });
      }
    }
  }

  function load() {
    $threads.attr('aria-busy', 'true');
    const query = { status: status };
    if (stepFilter) {
      query.stepId = stepFilter;
    }
    return $.getJSON(base, query)
      .done(render)
      .fail(function (xhr) { window.nabu.toast(problemText(xhr), { variant: 'danger' }); })
      .always(function () { $threads.attr('aria-busy', 'false'); });
  }

  /** The open-thread counts on the toolbar button and each step's button. */
  function refreshCounts() {
    return $.getJSON(base, { status: 'open' }).done(function (list) {
      const total = list.openCount;
      $('#comment-count').text(window.nabu.formatNumber(total)).prop('hidden', total === 0);
      $('#open-comments').attr('aria-label', total === 1 ? t('Comments (1 open)') : t('Comments ({0} open)', total));
      const perStep = {};
      list.threads.forEach(function (thread) {
        if (thread.first.stepId) {
          perStep[thread.first.stepId] = (perStep[thread.first.stepId] || 0) + 1;
        }
      });
      $('.step-comments-button').each(function () {
        const count = perStep[this.getAttribute('data-step-id')] || 0;
        const number = stepNumber(this.getAttribute('data-step-id'));
        $(this).find('.count').text(count > 0 ? window.nabu.formatNumber(count) : '');
        $(this).attr('aria-label', count === 1 ? t('Comments on step {0} (1 open)', number) : t('Comments on step {0} ({1} open)', number, count));
      });
    });
  }

  function reload() {
    return $.when(load(), refreshCounts());
  }

  // ---- Actions -----------------------------------------------------------------------------------------------------

  function add(body, $form, done) {
    const $submit = $form.find('button[type="submit"]').prop('disabled', true);
    window.nabu.api('POST', base, body)
      .done(function (saved) {
        warnNotNotified(saved);
        announce(t('Comment added.'));
        reload();
        $form.trigger('comment:saved');
        if ($form.hasClass('comment-reply-form')) {
          $form.remove();
        }
        if (done) {
          done();
        }
      })
      .fail(function (xhr) { window.nabu.toast(problemText(xhr), { variant: 'danger' }); })
      .always(function () { $submit.prop('disabled', false); });
  }

  function edit($comment, comment) {
    const $body = $comment.find('.comment-body').first();
    const $actions = $comment.find('.comment-actions').first().attr('hidden', true);
    const $form = $('<form novalidate></form>');
    const inputId = 'edit-' + comment.id;
    $('<label class="visually-hidden"></label>').attr('for', inputId).text(t('Edit comment')).appendTo($form);
    const $input = $('<textarea class="form-control form-control-sm" rows="3" maxlength="5000" required></textarea>').attr('id', inputId).appendTo($('<div class="position-relative"></div>').appendTo($form));
    const mention = mentionInput($input);
    mention.fill(comment.source);
    const $buttons = $('<div class="d-flex justify-content-end gap-2 mt-2"></div>').appendTo($form);
    $('<button type="button" class="btn btn-sm btn-outline-secondary"></button>').text(t('Cancel')).on('click', function () {
      $form.remove();
      $body.removeAttr('hidden');
      $actions.removeAttr('hidden');
    }).appendTo($buttons);
    $('<button type="submit" class="btn btn-sm btn-primary"></button>').text(t('Save')).appendTo($buttons);
    $body.attr('hidden', true).after($form);
    $form.on('submit', function (event) {
      event.preventDefault();
      window.nabu.api('PATCH', base + '/' + comment.id, { body: mention.source() })
        .done(function (saved) {
          warnNotNotified(saved);
          announce(t('Comment saved.'));
          load();
        })
        .fail(function (xhr) { window.nabu.toast(problemText(xhr), { variant: 'danger' }); });
    });
    $input.trigger('focus');
  }

  function remove(comment) {
    window.nabu.confirm(t('Delete this comment? This can\'t be undone.'), function () {
      window.nabu.api('DELETE', base + '/' + comment.id)
        .done(function () {
          announce(t('Comment deleted.'));
          reload();
        })
        .fail(function (xhr) { window.nabu.toast(problemText(xhr), { variant: 'danger' }); });
    });
  }

  function setResolved(threadId, resolved) {
    window.nabu.api('POST', base + '/' + threadId + (resolved ? '/resolve' : '/reopen'))
      .done(function () {
        announce(resolved ? t('Thread resolved.') : t('Thread reopened.'));
        reload();
      })
      .fail(function (xhr) { window.nabu.toast(problemText(xhr), { variant: 'danger' }); });
  }

  // ---- Wiring ------------------------------------------------------------------------------------------------------

  function filterStep(stepId) {
    stepFilter = stepId;
    if (stepId) {
      const label = stepLabel(stepId);
      $('#comment-step-filter-text').text(label);
      $('#comment-step-filter').removeAttr('hidden');
      $('#comment-form-label').text(t('Add a comment on step {0}', stepNumber(stepId) || ''));
    } else {
      $('#comment-step-filter').attr('hidden', true);
      $('#comment-form-label').text(t('Add a comment'));
    }
  }

  $('input[name="comment-status"]').on('change', function () {
    status = this.value;
    load();
  });

  $('#comment-step-filter-clear').on('click', function () {
    filterStep(null);
    load();
  });

  if (canComment) {
    const $form = $('#comment-form');
    const composer = mentionInput($('#comment-body'));
    $form.on('submit', function (event) {
      event.preventDefault();
      const body = composer.source();
      if (!body.trim()) {
        $('#comment-body').trigger('focus');
        return;
      }
      const request = { body: body };
      if (stepFilter) {
        request.stepId = stepFilter;
      }
      add(request, $form);
    });
    $form.on('comment:saved', function () { composer.reset(); });
  }

  // The viewer: a comment button on every step (not on the steps of guides shown on a page: they are another item's).
  $(isPage ? [] : '.guide-step[data-step-id]').each(function () {
    const stepId = this.getAttribute('data-step-id');
    const $button = $('<button type="button" class="btn btn-sm btn-link step-comments-button d-print-none"></button>')
      .attr('data-step-id', stepId)
      .append($('<i class="bi bi-chat-left-text" aria-hidden="true"></i>'), ' ', $('<span class="count"></span>'));
    $button.on('click', function () {
      filterStep(stepId);
      load();
      offcanvas.show();
    });
    $(this).children('.d-flex').first().append($button);
  });

  $('#open-comments').on('click', function () {
    filterStep(null);
    load();
    offcanvas.show();
  });

  // A link to a comment (from a notification) opens it.
  const target = /^#comment-([0-9a-fA-F-]{36})$/.exec(window.location.hash);
  if (target) {
    focusComment = target[1];
    status = 'all';
    $('#comment-status-all').prop('checked', true);
    load();
    offcanvas.show();
  }

  refreshCounts();
})(jQuery);
