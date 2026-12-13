// EDT-01 to EDT-05, IMG-01 to IMG-03, PRV-02: the guide editor. Every change is saved through the API as it is made:
// typing is debounced, everything else is sent at once. Saves go out one at a time in the order they were made, and
// each answer carries the new row versions (EDT-05: optimistic concurrency), so the editor never sends a stale one.
// When someone else saved first (409), the editor reloads the guide: if the fields being saved still hold what this
// editor last saw, nobody else touched them and the save is retried; otherwise the person is asked to reload.
// GEN-06 and EDT-08 (ADR 0033): section headings are rows of the list too. They are added, renamed in place, moved
// alone or with their steps, and removed like steps (their steps stay); only steps are numbered, straight through.
// EDT-07: callouts are rows too: a style and rich text, with no number or image.
// EDT-06 and EDT-13 (ADR 0056): each change is also recorded as an action that undo and redo reverse and replay through
// the same API calls; the keyboard shortcuts are at the end.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};
  const t = window.nabu.t;

  const DEBOUNCE_MS = 800;
  const UNDO_MS = 10000;
  const IMAGE_TYPES = ['image/png', 'image/jpeg', 'image/webp'];
  const SECTION = 'Section'; // StepKind.Section in the API
  const CALLOUT = 'Callout'; // StepKind.Callout
  const CALLOUT_ICONS = { Tip: 'bi-lightbulb', Note: 'bi-info-circle', Warning: 'bi-exclamation-triangle', Danger: 'bi-exclamation-octagon' };
  const canCapture = !!(navigator.mediaDevices && navigator.mediaDevices.getDisplayMedia); // EDT-10
  const ANNOTATION_PREVIEW_WIDTH = 1600; // a card draws annotations at most this many pixels wide, scaled to the card

  const data = JSON.parse(document.getElementById('editor-data').textContent);

  /** EDT-11 (ADR 0077): titles of the guides rows were copied from, by id: only those of guides the person can read. */
  const sourceTitles = $.extend({}, data.sourceTitles);
  const painter = window.nabu.annotations.create(data.annotationStyle);
  const guideUrl = '/api/v1/guides/' + data.id;
  const stepsUrl = guideUrl + '/steps';

  const $list = $('#step-list');
  const $status = $('#save-status');
  const $alert = $('#editor-alert');
  const $title = $('#guide-title');
  const $guideStatus = $('#guide-status');
  // EDT-06: the status the person last chose or a review set, which the undo of the next change puts back.
  let shownStatus = null;
  const template = document.getElementById('step-template');
  const sectionTemplate = document.getElementById('section-template');
  const calloutTemplate = document.getElementById('callout-template');

  /** Steps by ID, including deleted ones that can still be restored. */
  const steps = new Map();

  const guide = {
    rowVersion: data.rowVersion,
    base: { title: data.title, descriptionHtml: data.descriptionHtml, status: data.status },
    dirty: false,
    timer: null,
    quill: null
  };

  const saving = { tail: Promise.resolve(), running: 0, error: null, retrying: false, blocked: false };

  const HISTORY_LIMIT = 100;
  const history = { done: [], undone: [], editing: new Set() };
  const isMac = /Mac|iPhone|iPad/.test((navigator.userAgentData && navigator.userAgentData.platform) || navigator.platform || '');

  // ---------------------------------------------------------------- requests

  function problemTitle(xhr) {
    const body = xhr.responseJSON || {};
    if (body.errors) {
      const first = Object.values(body.errors)[0];
      if (first && first[0]) {
        return first[0];
      }
    }

    return body.title || t('Something went wrong.');
  }

  function isTransient(xhr) {
    return xhr.status === 0 || xhr.status === 429 || xhr.status >= 500;
  }

  /**
   * Sends one API request. Network failures and server errors are retried with a growing delay for as long as it
   * takes (the change is not lost while the connection is down); other errors are returned to the caller.
   */
  function send(method, url, body) {
    let delay = 1000;
    return new Promise(function (resolve, reject) {
      function attempt() {
        window.nabu.api(method, url, body).then(function (result) {
          if (saving.retrying) {
            saving.retrying = false;
            render();
          }

          resolve(result);
        }, function (xhr) {
          if (isTransient(xhr)) {
            saving.retrying = true;
            render();
            const retryAfter = parseInt(xhr.getResponseHeader && xhr.getResponseHeader('Retry-After'), 10);
            setTimeout(attempt, retryAfter > 0 ? retryAfter * 1000 : delay);
            delay = Math.min(delay * 2, 30000);
          } else {
            reject(xhr);
          }
        });
      }

      attempt();
    });
  }

  /** Runs `task` after every save queued before it. */
  function enqueue(task) {
    saving.running++;
    render();
    const run = saving.tail.then(function () {
      return saving.blocked ? undefined : task();
    });
    saving.tail = run.catch(function () { return undefined; });
    return run.finally(function () {
      saving.running--;
      render();
    });
  }

  /** Saves every pending change now; resolves when all saves are done. */
  function flushAll() {
    if (guide.dirty) {
      flushGuide();
    }

    steps.forEach(function (step) {
      if (step.dirty) {
        flushStep(step);
      }
    });
    return saving.tail;
  }

  // ---------------------------------------------------------------- status (EDT-05)

  function hasUnsaved() {
    if (guide.dirty || saving.running > 0) {
      return true;
    }

    for (const step of steps.values()) {
      if (step.dirty) {
        return true;
      }
    }

    return false;
  }

  function render() {
    let state = 'saved';
    let text = t('All changes saved');
    let icon = 'bi-check2-circle';
    if (saving.blocked) {
      state = 'blocked';
      text = t('Not saved');
      icon = 'bi-exclamation-octagon';
    } else if (saving.retrying) {
      state = 'retrying';
      text = t('Couldn’t save. Retrying…');
      icon = 'bi-wifi-off';
    } else if (saving.running > 0) {
      state = 'saving';
      text = t('Saving…');
      icon = 'bi-arrow-repeat';
    } else if (hasUnsaved()) {
      state = 'dirty';
      text = t('Unsaved changes');
      icon = 'bi-circle-fill';
    } else if (saving.error) {
      state = 'error';
      text = t('Not saved: {0}', saving.error);
      icon = 'bi-exclamation-triangle';
    }

    $status.attr('data-state', state);
    $status.find('i').attr('class', 'bi ' + icon + ' me-1');
    $status.find('.save-status-text').text(text);
  }

  /** Stops saving and asks the person to reload: their next change could overwrite someone else's. */
  function block(message) {
    saving.blocked = true;
    $alert.find('.editor-alert-text').text(message);
    $alert.prop('hidden', false);
    render();
    renderHistory();
  }

  function refuse(xhr) {
    saving.error = problemTitle(xhr);
    window.nabu.toast(saving.error, { variant: 'danger' });
    render();
  }

  /** Handles an error answer that is not a conflict. */
  function fail(xhr) {
    if (xhr.status === 404) {
      block(t('This guide or step no longer exists. Reload to see the guide as it is now.'));
    } else if (xhr.status === 403) {
      block(t('You can no longer edit this guide. Reload to see it.'));
    } else if (xhr.status === 401) {
      block(t('You were signed out. Reload to sign in again; your last changes were not saved.'));
    } else {
      refuse(xhr);
    }
  }

  // ---------------------------------------------------------------- answers

  function rowVersionsFrom(result) {
    if (result.guideRowVersion) {
      guide.rowVersion = result.guideRowVersion;
    }

    let unknown = false;
    const listed = new Set();
    (result.steps || []).forEach(function (position) {
      listed.add(position.id);
      const step = steps.get(position.id);
      if (step) {
        step.rowVersion = position.rowVersion;
      } else {
        unknown = true;
      }
    });

    steps.forEach(function (step) {
      if (!step.deleted && result.steps && !listed.has(step.id)) {
        unknown = true;
      }
    });

    if (unknown) {
      block(t('Someone else added or deleted steps in this guide. Reload to see their changes.'));
    }
  }

  function sameView(a, b) {
    return JSON.stringify(a || null) === JSON.stringify(b || null);
  }

  /** After a 409: retries when the fields being saved are unchanged on the server; otherwise asks for a reload. */
  function resolveConflict(isUnchanged, retry) {
    return send('GET', guideUrl).then(function (current) {
      if (!isUnchanged(current)) {
        block(t('Someone else changed this guide while you were editing. Reload to see their changes, then make yours again.'));
        return undefined;
      }

      guide.rowVersion = current.rowVersion;
      current.steps.forEach(function (s) {
        const step = steps.get(s.id);
        if (step) {
          step.rowVersion = s.rowVersion;
        }
      });
      return retry();
    }, fail);
  }

  // ---------------------------------------------------------------- undo and redo (EDT-06, ADR 0056)

  /** A text field the history can read and write; `before` holds its text while the person is in it. */
  function field(get, set, label) {
    return { get: get, set: set, label: label, before: null };
  }

  /** The person enters a field: what it holds now is what undoing their edit puts back. */
  function beginEdit(f) {
    if (f.before === null) {
      f.before = f.get();
      history.editing.add(f);
    }
  }

  /** The person leaves a field: a change becomes one action. */
  function endEdit(f) {
    if (f.before === null) {
      return;
    }

    const before = f.before;
    const after = f.get();
    f.before = null;
    history.editing.delete(f);
    if (after !== before) {
      record({
        label: f.label(),
        undo: function () { f.set(before); },
        redo: function () { f.set(after); }
      });
    }
  }

  /** Ends the visit to every field, so an edit is in the history before what comes after it. */
  function closeEdits() {
    Array.from(history.editing).forEach(endEdit);
  }

  /** Records a change the person made; a new change cannot be redone past. */
  function record(action) {
    closeEdits();
    history.done.push(action);
    if (history.done.length > HISTORY_LIMIT) {
      history.done.shift();
    }

    history.undone = [];
    renderHistory();
  }

  /** Drops actions that no longer apply (the layers of a screenshot that was replaced). */
  function forget(predicate) {
    history.done = history.done.filter(function (a) { return !predicate(a); });
    history.undone = history.undone.filter(function (a) { return !predicate(a); });
    renderHistory();
  }

  function undo() {
    closeEdits();
    if (saving.blocked || !history.done.length) {
      return;
    }

    const action = history.done.pop();
    history.undone.push(action);
    action.undo();
    announce(t('Undone: {0}', action.label));
    renderHistory();
  }

  function redo() {
    closeEdits();
    if (saving.blocked || !history.undone.length) {
      return;
    }

    const action = history.undone.pop();
    history.done.push(action);
    action.redo();
    announce(t('Redone: {0}', action.label));
    renderHistory();
  }

  /** The Undo of a toast: Undo itself when the action is the latest, else that action alone. */
  function undoAction(action) {
    const index = history.done.indexOf(action);
    if (index < 0 || saving.blocked) {
      return;
    }

    if (index === history.done.length - 1) {
      undo();
      return;
    }

    history.done.splice(index, 1);
    action.undo();
    announce(t('Undone: {0}', action.label));
    renderHistory();
  }

  // Key names are translated: a German keyboard says Strg, not Ctrl.
  const historyKeys = isMac ? { undo: t('⌘Z'), redo: t('⇧⌘Z') } : { undo: t('Ctrl+Z'), redo: t('Ctrl+Y') };

  function renderHistory() {
    const last = history.done[history.done.length - 1];
    const next = history.undone[history.undone.length - 1];
    $('#undo').prop('disabled', saving.blocked || !last)
      .attr('aria-label', last ? t('Undo: {0}', last.label) : t('Undo'))
      .attr('title', t('{0} ({1})', last ? t('Undo: {0}', last.label) : t('Undo'), historyKeys.undo));
    $('#redo').prop('disabled', saving.blocked || !next)
      .attr('aria-label', next ? t('Redo: {0}', next.label) : t('Redo'))
      .attr('title', t('{0} ({1})', next ? t('Redo: {0}', next.label) : t('Redo'), historyKeys.redo));
  }

  /** Tells screen readers what an undo or redo did (the live region is polite: it waits for a pause). */
  function announce(text) {
    const $region = $('#history-announcer');
    $region.text('');
    setTimeout(function () { $region.text(text); }, 50);
  }

  function numberOf(step) {
    return step.$card.find('.step-number').text();
  }

  /** What an action on a row is called: steps by their number, headings and callouts by what they are. */
  function labelOf(step, stepLabel, sectionLabel, calloutLabel) {
    return step.kind === SECTION ? sectionLabel : step.kind === CALLOUT ? calloutLabel : stepLabel;
  }

  // ---------------------------------------------------------------- guide fields (EDT-04)

  function normaliseTitle(value) {
    return value.split(/\s+/).filter(Boolean).join(' ');
  }

  function quillHtml(quill) {
    return window.nabu.richText.html(quill);
  }

  function scheduleGuide() {
    guide.dirty = true;
    clearTimeout(guide.timer);
    guide.timer = setTimeout(flushGuide, DEBOUNCE_MS);
    render();
  }

  function flushGuide() {
    clearTimeout(guide.timer);
    guide.timer = null;
    if (!guide.dirty) {
      return saving.tail;
    }

    guide.dirty = false;
    return enqueue(function () { return saveGuide(false); });
  }

  function saveGuide(retried) {
    const title = normaliseTitle($title.val());
    const body = {
      rowVersion: guide.rowVersion,
      descriptionHtml: quillHtml(guide.quill)
    };
    if (title) {
      body.title = title;
    }

    // COL-04: the status is sent only when the person changed it; a review may have changed it meanwhile.
    const statusChanged = $guideStatus.val() !== guide.base.status;
    if (statusChanged) {
      body.status = $guideStatus.val();
    }

    return send('PATCH', guideUrl, body).then(function (result) {
      guide.rowVersion = result.rowVersion;
      guide.base = { title: result.title, descriptionHtml: result.descriptionHtml, status: result.status };
      saving.error = null;
      document.title = t('Edit {0}', result.title) + ' · Nabu';
    }, function (xhr) {
      if (xhr.status === 409 && !retried) {
        return resolveConflict(function (current) {
          const unchanged = current.title === guide.base.title && current.descriptionHtml === guide.base.descriptionHtml &&
            (!statusChanged || current.status === guide.base.status);
          if (unchanged && !statusChanged) {
            guideChanged({ status: current.status });
          }

          return unchanged;
        }, function () { return saveGuide(true); });
      }

      return xhr.status === 409 ? block(t('Someone else changed this guide while you were editing. Reload to see their changes.')) : fail(xhr);
    });
  }

  // ---------------------------------------------------------------- steps

  // EDT-01: the rich-text boxes (wwwroot/js/rich-text.js). EDT-07: a step's box also offers callouts.
  function makeQuill(element, placeholder, onChange, options) {
    return window.nabu.richText.create(element, placeholder, onChange, options);
  }

  function setHtml(quill, html) {
    window.nabu.richText.setHtml(quill, html);
  }

  /**
   * PRV-07 (ADR 0043): the image editors work on, with every blur and redaction baked in (never the stored screenshot,
   * which only the workspace's Owners and Admins open). The step's row version makes the browser fetch it again after
   * each change, since moving or removing a blur changes the picture.
   */
  function imageUrl(step, version) {
    return '/guides/' + data.id + '/steps/' + step.id + '/editable' + (version ? '?v=' + encodeURIComponent(version) : '');
  }

  /** GEN-07: the widest the editor shows a step card's image, in CSS pixels (the column is at most 60rem). */
  const EDITOR_COLUMN = 960;

  /** GEN-07 (ADR 0028): the sizes the server renders, smallest first; the image itself stands in for the rest. */
  const RENDITION_WIDTHS = [400, 800, 1280, 1920];

  /** GEN-07 (ADR 0074): the editor's image at each size narrower than the image, then the image itself. */
  function editorSrcset(url, width) {
    const join = url.indexOf('?') >= 0 ? '&' : '?';
    return RENDITION_WIDTHS.filter(function (w) { return w < width; })
      .map(function (w) { return url + join + 'w=' + w + ' ' + w + 'w'; })
      .concat([url + ' ' + width + 'w'])
      .join(', ');
  }

  function createStep(model) {
    if (model.kind === SECTION) {
      return createSection(model);
    }

    if (model.kind === CALLOUT) {
      return createCallout(model);
    }

    const $card = $(template.content.firstElementChild.cloneNode(true));
    const step = {
      id: model.id,
      rowVersion: model.rowVersion,
      image: null,
      view: model.view || null,
      base: { instructionHtml: model.instructionHtml, view: model.view || null },
      needsReview: model.needsReview,
      reviewDueUtc: model.reviewDueUtc || null,
      dirty: false,
      deleted: false,
      timer: null,
      $card: $card,
      quill: null,
      changes: function () { return { instructionHtml: quillHtml(step.quill) }; }
    };
    if (model.image) {
      // Always the stable address: signed /media URLs from the API expire, the editor may stay open for hours.
      step.image = { url: imageUrl(step, model.rowVersion), width: model.image.width, height: model.image.height };
    }

    $card.attr('data-step-id', step.id);
    $card.find('.step-review').prop('hidden', !step.needsReview);
    // CAP-14 (ADR 0076): a click into a frame the extension could not reach says so.
    $card.find('.step-review-text').prop('hidden', !!model.frameNotReached);
    $card.find('.step-frame-text').prop('hidden', !model.frameNotReached);
    const editor = $card.find('.step-editor')[0];
    step.quill = makeQuill(editor, t('Describe this step'), function () {
      scheduleStep(step);
      describeImage(step);
    }, { callouts: true });
    setHtml(step.quill, model.instructionHtml);
    step.text = field(
      function () { return quillHtml(step.quill); },
      function (html) {
        reveal($card[0]); // EDT-08: an undone or redone edit shows where it happens
        setHtml(step.quill, html);
        step.quill.history.clear();
        scheduleStep(step);
        flushStep(step);
      },
      function () { return t('Edit step {0}', numberOf(step)); });
    // Quill reports a blur only when the selection changes, which leaving with Tab does not do: the focus events do.
    step.quill.root.addEventListener('focusin', function () { beginEdit(step.text); });
    step.quill.root.addEventListener('focusout', function () {
      endEdit(step.text);
      flushStep(step);
    });
    step.quill.on('selection-change', function (range) {
      if (!range) {
        flushStep(step);
      }
    });
    // EDT-09: where "Split at the cursor" splits. Quill moves the cursor silently as the person types, and only
    // editor-change reports that, so a split after typing happens where the cursor is, not where it was put.
    step.quill.on('editor-change', function (type, range) {
      if (type === 'selection-change' && range) {
        step.lastIndex = range.index;
      }
    });
    step.quill.root.setAttribute('aria-label', t('Instruction'));
    step.quill.root.addEventListener('paste', function (e) { pasteIntoText(step, e); }, true);
    showSource($card, model);
    renderMedia(step);
    steps.set(step.id, step);
    return step;
  }

  /**
   * EDT-11 (ADR 0077): under a copied row, where it came from: the source guide's title, linked to it, when the person
   * can read it; otherwise only that it came from another guide, so a title they may not see never reaches them.
   */
  function showSource($card, model) {
    const $line = $card.find('.step-source');
    const from = model.copiedFrom;
    if (!from) {
      $line.prop('hidden', true).empty();
      return;
    }

    const icon = $('<i class="bi bi-box-arrow-in-down me-1" aria-hidden="true"></i>');
    if (!Object.prototype.hasOwnProperty.call(sourceTitles, from.guideId)) {
      $line.empty().append(icon, document.createTextNode(t('Copied from another guide'))).prop('hidden', false);
      return;
    }

    const text = t('Copied from {0}');
    const at = text.indexOf('{0}');
    const link = $('<a></a>').attr('href', '/guides/' + encodeURIComponent(from.guideId)).text(sourceTitles[from.guideId]);
    $line.empty().append(
      icon,
      document.createTextNode(at < 0 ? text + ' ' : text.slice(0, at)),
      link,
      document.createTextNode(at < 0 ? '' : text.slice(at + 3))
    ).prop('hidden', false);
  }

  /** A11Y-03: a screenshot's alternative text comes from its step's text, as readers get it (ScreenshotText on the server). */
  function describeImage(step) {
    const img = step.$card.find('.step-original')[0];
    if (!img) {
      return;
    }

    let text = step.quill ? step.quill.getText().replace(/\s+/g, ' ').trim() : '';
    if (text.length > 150) {
      text = text.slice(0, 149).trimEnd() + '…';
    }

    img.setAttribute('alt', text ? t('Screenshot of this step: {0}', text) : t('Screenshot of this step'));
  }

  /** The text of sanitised HTML from the server; DOMParser runs no script and loads nothing. */
  function textOf(html) {
    return new DOMParser().parseFromString(html || '', 'text/html').body.textContent.trim();
  }

  /** Plain text as the one escaped paragraph the server stores a heading as. */
  function paragraph(text) {
    return $('<p>').text(text).prop('outerHTML');
  }

  /** GEN-06: a section heading, renamed in place with the same autosave as step text. An empty title is never saved. */
  function createSection(model) {
    const $card = $(sectionTemplate.content.firstElementChild.cloneNode(true));
    const $input = $card.find('.section-title');
    const $feedback = $card.find('.section-title-feedback');
    const section = {
      id: model.id,
      kind: SECTION,
      rowVersion: model.rowVersion,
      view: null,
      base: { instructionHtml: model.instructionHtml, view: null },
      dirty: false,
      deleted: false,
      timer: null,
      $card: $card,
      changes: function () {
        return { instructionHtml: paragraph(normaliseTitle($input.val()) || textOf(section.base.instructionHtml)) };
      }
    };

    function setInvalid(invalid) {
      $input.toggleClass('is-invalid', invalid).attr('aria-invalid', invalid ? 'true' : null);
      $feedback.text(invalid ? t('Enter a section title.') : '');
    }

    section.text = field(
      function () { return normaliseTitle($input.val()) || textOf(section.base.instructionHtml); },
      function (title) {
        $input.val(title);
        setInvalid(false);
        scheduleStep(section);
        flushStep(section);
      },
      function () { return t('Rename section heading'); });
    $card.attr('data-step-id', section.id);
    showSource($card, model);
    $input.val(textOf(model.instructionHtml));
    $input.on('focus', function () {
      beginEdit(section.text);
    }).on('input', function () {
      const empty = normaliseTitle($input.val()) === '';
      setInvalid(empty);
      if (empty) {
        clearTimeout(section.timer);
        section.dirty = false;
        render();
      } else {
        scheduleStep(section);
      }
    }).on('blur', function () {
      if (normaliseTitle($input.val()) === '') {
        // Removing the heading is its own button; an emptied title goes back to the saved one.
        $input.val(textOf(section.base.instructionHtml));
        setInvalid(false);
      }

      endEdit(section.text);
      flushStep(section);
    }).on('keydown', function (e) {
      if (e.key === 'Enter') {
        e.preventDefault();
        $input.trigger('blur');
      }
    });
    steps.set(section.id, section);
    return section;
  }

  /** EDT-07: a callout: its style is saved at once, its text with the same autosave as step text. */
  function createCallout(model) {
    const $card = $(calloutTemplate.content.firstElementChild.cloneNode(true));
    const $style = $card.find('.callout-style');
    const callout = {
      id: model.id,
      kind: CALLOUT,
      rowVersion: model.rowVersion,
      view: null,
      style: model.calloutStyle || 'Tip',
      base: { instructionHtml: model.instructionHtml, view: null, calloutStyle: model.calloutStyle || 'Tip' },
      dirty: false,
      deleted: false,
      timer: null,
      $card: $card,
      quill: null,
      changes: function () { return { instructionHtml: quillHtml(callout.quill) }; }
    };

    function showStyle() {
      $style.val(callout.style);
      $card.attr('data-callout-style', callout.style);
      $card.find('.callout-icon').attr('class', 'bi callout-icon fs-5 flex-shrink-0 ' + (CALLOUT_ICONS[callout.style] || CALLOUT_ICONS.Note));
    }

    $card.attr('data-step-id', callout.id);
    showSource($card, model);
    callout.quill = makeQuill($card.find('.step-editor')[0], t('Write the callout'), function () { scheduleStep(callout); });
    setHtml(callout.quill, model.instructionHtml);
    callout.quill.root.setAttribute('aria-label', t('Callout text'));
    callout.text = field(
      function () { return quillHtml(callout.quill); },
      function (html) {
        reveal($card[0]);
        setHtml(callout.quill, html);
        callout.quill.history.clear();
        scheduleStep(callout);
        flushStep(callout);
      },
      function () { return t('Edit callout'); });
    callout.quill.root.addEventListener('focusin', function () { beginEdit(callout.text); });
    callout.quill.root.addEventListener('focusout', function () {
      endEdit(callout.text);
      flushStep(callout);
    });
    callout.setStyle = function (style) {
      callout.style = style;
      showStyle();
      enqueue(function () {
        return saveStep(callout, function () { return { calloutStyle: style }; }, false).then(function (result) {
          if (result && result.step) {
            callout.base.calloutStyle = result.step.calloutStyle;
          }
        });
      });
    };
    $style.on('change', function () {
      const before = callout.style;
      const after = this.value;
      if (after === before) {
        return;
      }

      record({
        label: t('Change the callout style'),
        undo: function () { callout.setStyle(before); },
        redo: function () { callout.setStyle(after); }
      });
      callout.setStyle(after);
    });
    showStyle();
    steps.set(callout.id, callout);
    return callout;
  }

  function scheduleStep(step) {
    step.dirty = true;
    if (step.needsReview) {
      step.needsReview = false;
      step.$card.find('.step-review').prop('hidden', true);
    }

    clearTimeout(step.timer);
    step.timer = setTimeout(function () { flushStep(step); }, DEBOUNCE_MS);
    render();
  }

  function flushStep(step) {
    clearTimeout(step.timer);
    step.timer = null;
    if (!step.dirty) {
      return saving.tail;
    }

    step.dirty = false;
    return enqueue(function () {
      return saveStep(step, step.changes, false);
    });
  }

  /** Saves a change to one step; `changes` is read when the save goes out, so it sends the latest text. */
  function saveStep(step, changes, retried) {
    if (step.deleted) {
      return Promise.resolve();
    }

    const body = $.extend({ rowVersion: step.rowVersion }, changes());
    return send('PATCH', stepsUrl + '/' + step.id, body).then(function (result) {
      rowVersionsFrom(result);
      step.base = { instructionHtml: result.step.instructionHtml, view: result.step.view || null, calloutStyle: result.step.calloutStyle || null };
      saving.error = null;
      return result;
    }, function (xhr) {
      if (xhr.status === 409 && !retried) {
        return resolveConflict(function (current) {
          const server = current.steps.find(function (s) { return s.id === step.id; });
          return !!server && server.instructionHtml === step.base.instructionHtml && sameView(server.view, step.base.view)
            && (server.calloutStyle || null) === (step.base.calloutStyle || null);
        }, function () { return saveStep(step, changes, true); });
      }

      return xhr.status === 409 ? block(t('Someone else changed this step while you were editing. Reload to see their changes.')) : fail(xhr);
    });
  }

  function visibleSteps() {
    return $list.children('.step-card').map(function () { return steps.get(this.getAttribute('data-step-id')); }).get();
  }

  function renumber() {
    let number = 0;
    visibleSteps().forEach(function (step) {
      if (step.kind !== SECTION && step.kind !== CALLOUT) {
        number++;
        step.$card.find('.step-number').text(number);
        step.$card.find('.step-extension-capture').text(t('Capture for step {0}', number));
        step.$card.attr('aria-label', t('Step {0}', number));
      }
    });
    $('#no-steps').prop('hidden', number > 0);
    applyCollapse();
  }

  function placeCard(step, positions) {
    // Put the card where the server says it is, relative to the visible cards.
    const ids = positions.map(function (p) { return p.id; });
    const index = ids.indexOf(step.id);
    let before = null;
    for (let i = index + 1; i < ids.length; i++) {
      const next = steps.get(ids[i]);
      if (next && !next.deleted && next.$card[0].parentNode === $list[0]) {
        before = next.$card[0];
        break;
      }
    }

    $list[0].insertBefore(step.$card[0], before);
    reveal(step.$card[0]); // EDT-08: a row added or brought back is never hidden in a collapsed section
    renumber();
  }

  // ---------------------------------------------------------------- collapsed sections (EDT-08)

  // A heading's toggle hides the rows under it, up to the next heading. Which sections are collapsed is the person's
  // own preference for this guide, kept in this browser (localStorage) and never sent to the server. A row that is
  // added, restored, moved or undone into a collapsed section, or that has the focus, opens it again.
  const COLLAPSED_KEY = 'nabu.editor.collapsed.' + data.id;
  const collapsed = new Set(readCollapsed());

  function readCollapsed() {
    try {
      const ids = JSON.parse(window.localStorage.getItem(COLLAPSED_KEY) || '[]');
      return Array.isArray(ids) ? ids.filter(function (id) { return typeof id === 'string'; }) : [];
    } catch (e) {
      return []; // storage turned off, or not what this script wrote
    }
  }

  function writeCollapsed() {
    try {
      if (collapsed.size === 0) {
        window.localStorage.removeItem(COLLAPSED_KEY);
      } else {
        window.localStorage.setItem(COLLAPSED_KEY, JSON.stringify(Array.from(collapsed)));
      }
    } catch (e) {
      // Without storage, sections stay as they are until the page is left.
    }
  }

  /** The heading a row is under, or null for a row before the first heading. */
  function headingOf(card) {
    let previous = card.previousElementSibling;
    while (previous && !previous.classList.contains('section-card')) {
      previous = previous.previousElementSibling;
    }

    return previous ? steps.get(previous.getAttribute('data-step-id')) || null : null;
  }

  /** The rows the person can see now. */
  function shownRows() {
    return Array.prototype.filter.call($list[0].children, function (card) { return !card.hidden; });
  }

  /**
   * After rows moved: a row that could be seen before is never hidden by the move (a heading moved above it, or it
   * moved under a collapsed heading); its section opens instead.
   */
  function keepShown(shown) {
    applyCollapse();
    shown.forEach(function (card) {
      if (card.hidden) {
        reveal(card);
      }
    });
  }

  /** Opens the collapsed section a row of the list is in, if any, so the row can be seen. */
  function reveal(card) {
    if (!card || card.parentNode !== $list[0] || card.classList.contains('section-card')) {
      return;
    }

    const heading = headingOf(card);
    if (heading && collapsed.has(heading.id)) {
      collapsed.delete(heading.id);
      writeCollapsed();
      applyCollapse();
    }
  }

  function toggleSection(section) {
    if (collapsed.has(section.id)) {
      collapsed.delete(section.id);
    } else {
      collapsed.add(section.id);
    }

    writeCollapsed();
    applyCollapse();
  }

  /** Hides the rows of collapsed sections and shows the others; each heading's toggle says which it is. */
  function applyCollapse() {
    const focused = document.activeElement && $list[0].contains(document.activeElement) ? $(document.activeElement).closest('.step-card')[0] : null;
    if (focused) {
      reveal(focused); // never hide what the person is in
    }

    let heading = null;
    let rows = 0;
    function showToggle() {
      if (!heading) {
        return;
      }

      const shut = collapsed.has(heading.id);
      heading.$card.toggleClass('section-collapsed', shut);
      heading.$card.find('.section-toggle').attr('aria-expanded', shut ? 'false' : 'true')
        .attr('title', shut ? t('Expand section') : t('Collapse section'))
        .find('.bi').attr('class', 'bi ' + (shut ? 'bi-chevron-right' : 'bi-chevron-down'));
      heading.$card.find('.section-hidden-count').prop('hidden', !shut || rows === 0)
        .text(rows === 1 ? t('1 item hidden') : t('{0} items hidden', rows));
    }

    Array.prototype.forEach.call($list[0].children, function (card) {
      if (card.classList.contains('section-card')) {
        showToggle();
        heading = steps.get(card.getAttribute('data-step-id')) || null;
        rows = 0;
        card.hidden = false;
        return;
      }

      rows++;
      card.hidden = !!heading && collapsed.has(heading.id);
    });
    showToggle();
  }

  // ---------------------------------------------------------------- media (IMG-01 to IMG-03, EDT-03)

  function percent(value) {
    return (value * 100) + '%';
  }

  function renderMedia(step) {
    const $card = step.$card;
    const $figure = $card.find('.step-figure');
    const $dropzone = $card.find('.step-dropzone');
    $card.find('.step-has-image-only').prop('hidden', !step.image);
    $card.find('.step-can-capture').prop('hidden', !canCapture);
    if (!step.image) {
      $figure.prop('hidden', true);
      $dropzone.prop('hidden', false);
      return;
    }

    $dropzone.prop('hidden', true);
    $figure.prop('hidden', false);
    const W = step.image.width;
    const H = step.image.height;
    const view = step.view || {};
    const crop = view.crop || { x: 0, y: 0, width: W, height: H };
    const frame = $card.find('.step-frame')[0];
    const img = $card.find('.step-original')[0];
    frame.style.aspectRatio = crop.width + ' / ' + crop.height;

    // IMG-02: a cropped screenshot is zoomed to the full width, as readers will see it; otherwise at most its size.
    frame.style.maxWidth = view.crop ? '' : W + 'px';
    img.style.width = percent(W / crop.width);
    // The height too, not left to the picture: with sizes="auto" the browser lays the image out as if it had no size
    // of its own (size containment, 300 by 150 pixels), so a height of auto would squash it into a strip.
    img.style.height = percent(H / crop.height);
    img.style.left = percent(-crop.x / crop.width);
    img.style.top = percent(-crop.y / crop.height);
    // GEN-07 (ADR 0074): the card loads the smallest copy that is sharp at the size it is shown; the image editor
    // still opens the full image, as it draws over exact pixels (ADR 0028).
    const srcset = editorSrcset(step.image.url, W);
    const sizes = 'auto, ' + Math.round((view.crop ? EDITOR_COLUMN : Math.min(W, EDITOR_COLUMN)) * (W / crop.width)) + 'px';
    if (img.getAttribute('sizes') !== sizes) {
      img.setAttribute('sizes', sizes);
    }

    if (img.getAttribute('srcset') !== srcset) {
      img.setAttribute('srcset', srcset);
    }

    if (img.getAttribute('src') !== step.image.url) {
      img.setAttribute('src', step.image.url);
    }

    describeImage(step);
    $(frame).find('.step-layer').remove();
    function layer(kind, r) {
      const el = document.createElement('span');
      el.className = 'step-layer step-layer-' + kind;
      el.style.left = percent((r.x - crop.x) / crop.width);
      el.style.top = percent((r.y - crop.y) / crop.height);
      el.style.width = percent(r.width / crop.width);
      el.style.height = percent(r.height / crop.height);
      frame.appendChild(el);
    }

    (view.blurs || []).forEach(function (b) { layer('blur', b); });
    (view.redactions || []).forEach(function (r) { layer(r.kept ? 'redaction-kept' : 'redaction', r.box); });
    const annotations = view.annotations || [];
    if (annotations.length) {
      drawAnnotations(frame, img, annotations, W, H);
    }

    if (view.highlight && view.highlightVisible !== false) {
      layer('highlight', view.highlight);
    }

    $(frame).attr('data-layers', JSON.stringify({ crop: !!view.crop, blurs: (view.blurs || []).length, redactions: (view.redactions || []).length, annotations: annotations.length, highlight: !!view.highlight && view.highlightVisible !== false }));
    const pending = pendingRedactions(step);
    $card.find('.step-redactions-pending').prop('hidden', pending === 0)
      .text(pending === 1 ? t('1 area to review') : t('{0} areas to review', pending));
    renderSuggestedCrop(step);
    renderReview();
  }

  function sameRect(a, b) {
    return !!a && !!b && a.x === b.x && a.y === b.y && a.width === b.width && a.height === b.height;
  }

  /** GEN-05 (ADR 0033, amended): whether the step's screenshot is cropped as generation suggested. */
  function zoomedAsSuggested(view) {
    return !!view && sameRect(view.crop, view.suggestedCrop);
  }

  /**
   * GEN-05 (ADR 0033, amended): a step generated with a crop suggested around what was clicked has one button that
   * applies it, or shows the whole screenshot again while it is applied. Its name says what it does next.
   */
  function renderSuggestedCrop(step) {
    const view = step.view || {};
    const $button = step.$card.find('.step-suggested-crop');
    if (!view.suggestedCrop) {
      $button.prop('hidden', true);
      return;
    }

    const zoomed = zoomedAsSuggested(view);
    $button.prop('hidden', false).attr('data-zoomed', zoomed ? 'true' : 'false').empty()
      .append($('<i class="bi me-1" aria-hidden="true"></i>').addClass(zoomed ? 'bi-zoom-out' : 'bi-zoom-in'))
      .append(document.createTextNode(zoomed ? t('Show the whole screenshot') : t('Zoom in as suggested')));
  }

  /** GEN-05: applies the suggested crop, or takes the crop off; Undo puts back the crop the step had, whatever it was. */
  function toggleSuggestedCrop(step) {
    const view = step.view || {};
    if (!step.image || !view.suggestedCrop || saving.blocked) {
      return;
    }

    flushStep(step);
    const zoomed = zoomedAsSuggested(view);
    const before = step.view;
    const after = $.extend({}, view, { crop: zoomed ? null : view.suggestedCrop });
    record({
      label: zoomed ? t('Show the whole screenshot of step {0}', numberOf(step)) : t('Zoom in on step {0}', numberOf(step)),
      stepId: step.id,
      kind: 'view',
      undo: function () { saveView(step, before); },
      redo: function () { saveView(step, after); }
    });
    saveView(step, after);
  }

  /**
   * IMG-04 to IMG-07 (ADR 0055): the step's annotations over its screenshot, drawn by the painter the image editor and
   * the server's renderer share. The canvas covers the whole screenshot, like the image, so the frame crops both alike.
   */
  function drawAnnotations(frame, img, annotations, width, height) {
    const canvas = document.createElement('canvas');
    const scale = Math.min(1, ANNOTATION_PREVIEW_WIDTH / width);
    canvas.className = 'step-layer step-layer-annotations';
    canvas.setAttribute('aria-hidden', 'true');
    canvas.width = Math.max(1, Math.round(width * scale));
    canvas.height = Math.max(1, Math.round(height * scale));
    canvas.style.width = img.style.width;
    canvas.style.left = img.style.left;
    canvas.style.top = img.style.top;
    frame.appendChild(canvas);
    painter.ready().then(function () {
      const ctx = canvas.getContext('2d');
      ctx.scale(scale, scale);
      painter.drawAll(ctx, annotations, width, height);
      canvas.setAttribute('data-drawn', 'true');
    });
  }

  // ---------------------------------------------------------------- redaction review (PRV-03, PRV-07)

  function pendingRedactions(step) {
    return ((step.view && step.view.redactions) || []).filter(function (r) { return !r.kept; }).length;
  }

  function isBlurred(step) {
    const view = step.view || {};
    return !step.deleted && !!step.image && ((view.blurs || []).length > 0 || (view.redactions || []).length > 0);
  }

  /** The banner over the steps: what waits for review, until when, and Finish review. */
  function renderReview() {
    const blurred = Array.from(steps.values()).filter(isBlurred);
    const $review = $('#redaction-review');
    $review.prop('hidden', blurred.length === 0);
    if (blurred.length === 0) {
      return;
    }

    const pending = blurred.reduce(function (sum, step) { return sum + pendingRedactions(step); }, 0);
    const due = blurred.map(function (step) { return step.reviewDueUtc; }).filter(Boolean).sort()[0];
    const parts = [];
    if (pending > 0) {
      parts.push(pending === 1
        ? t('Nabu blurred 1 area that looks like personal data. Check it in the image editor of its step: keep it, or remove it if it is not.')
        : t('Nabu blurred {0} areas that look like personal data. Check them in the image editors of their steps: keep them, or remove those that are not.', pending));
    }

    parts.push(due
      ? t('Blurred areas can be changed until {0}, until the guide is published, or until you finish the review. Then they become part of the screenshots for good.', window.nabu.formatDateTime(due))
      : t('Blurred areas can be changed until the guide is published or you finish the review. Then they become part of the screenshots for good.'));
    $('#redaction-review-text').text(parts.join(' '));
  }

  /** Finish review: everything blurred is drawn into the screenshots by a job; the steps are reloaded when it is done. */
  function finishReview() {
    if (saving.blocked) {
      return;
    }

    window.nabu.confirm(t('Finish the review? Everything blurred in this guide\'s screenshots becomes part of them for good, and nobody can remove it afterwards.'), function () {
      const $button = $('#finish-review').prop('disabled', true);
      flushAll().then(function () {
        return send('POST', guideUrl + '/redactions/finish');
      }).then(function () {
        window.nabu.toast(t('Finishing the review…'));
        return waitUntilFlattened(0);
      }).then(function () {
        window.nabu.toast(t('The review is finished: what was blurred is now part of the screenshots.'), { variant: 'success' });
      }, function (xhr) {
        if (xhr && xhr.status !== undefined) {
          fail(xhr);
        }
      }).finally(function () {
        $button.prop('disabled', false);
      });
    });
  }

  /** Reloads the guide until no screenshot has blurred layers left, then shows the flattened images. */
  function waitUntilFlattened(attempt) {
    return send('GET', guideUrl).then(function (current) {
      const waiting = current.steps.some(function (s) { return s.view && ((s.view.blurs || []).length > 0 || (s.view.redactions || []).length > 0); });
      if (waiting && attempt < 40) {
        return new Promise(function (resolve) { setTimeout(resolve, 1500); }).then(function () { return waitUntilFlattened(attempt + 1); });
      }

      refreshImages(current);
      return undefined;
    });
  }

  /** Takes the server's layers, images and row versions for steps whose picture changed (PRV-07: after flattening). */
  function refreshImages(current) {
    current.steps.forEach(function (s) {
      const step = steps.get(s.id);
      if (!step || !step.image || !s.image) {
        return;
      }

      step.reviewDueUtc = s.reviewDueUtc || null;
      if (!sameView(s.view, step.view)) {
        step.rowVersion = s.rowVersion;
        step.view = s.view || null;
        step.base = { instructionHtml: step.base.instructionHtml, view: step.view };
        step.image.url = imageUrl(step, s.rowVersion);
        renderMedia(step);
      }
    });
    renderReview();
  }

  function editImage(step) {
    if (!step.image || saving.blocked) {
      return;
    }

    flushStep(step);
    window.nabu.imageEditor.open({ url: step.image.url, width: step.image.width, height: step.image.height, view: step.view, maxBlurs: data.maxBlurs, style: data.annotationStyle })
      .then(function (view) {
        if (!view || sameView(view, step.view)) {
          return;
        }

        const before = step.view;
        record({
          label: t('Edit the image of step {0}', numberOf(step)),
          stepId: step.id,
          kind: 'view',
          undo: function () { saveView(step, before); },
          redo: function () { saveView(step, view); }
        });
        saveView(step, view);
      });
  }

  /** Saves a screenshot's layers (IMG-01 to IMG-08); the card shows them at once, and again as the server stored them. */
  function saveView(step, view) {
    if (step.deleted || !step.image) {
      return;
    }

    const previous = step.view;
    step.view = view;
    renderMedia(step);
    enqueue(function () {
      return saveStep(step, function () { return { view: view }; }, false).then(function (result) {
        if (result && result.step) {
          step.view = result.step.view || null;
          step.reviewDueUtc = result.step.reviewDueUtc || null;
          step.image.url = imageUrl(step, step.rowVersion);
          renderMedia(step);
        } else if (!result) {
          step.view = previous;
          renderMedia(step);
        }
      });
    });
  }

  function imageFrom(dataTransfer) {
    const files = dataTransfer && dataTransfer.files ? Array.prototype.slice.call(dataTransfer.files) : [];
    return files.find(function (f) { return IMAGE_TYPES.indexOf(f.type) >= 0; }) || null;
  }

  /** Shows a step's screenshot and layers as the server answered for it (after it was replaced, removed or brought back). */
  function showServerImage(step, model) {
    step.image = model && model.image ? { url: imageUrl(step, step.rowVersion), width: model.image.width, height: model.image.height } : null;
    step.view = (model && model.view) || null;
    step.reviewDueUtc = (model && model.reviewDueUtc) || null;
    step.base = { instructionHtml: step.base.instructionHtml, view: step.view };
    renderMedia(step);
    renderReview();
  }

  /**
   * EDT-06 and EDT-10 (ADR 0056, amended): an action that changed a step's screenshot: an upload, a paste, a capture or
   * a removal. `back` and `forward` say what undo and redo put on the step: a token the server answered with (it keeps
   * the screenshot; the editor never sends a file's key), null for no screenshot, or undefined while not known. Each
   * undo and redo answers with the token for the way back.
   */
  function imageAction(label, step) {
    const action = { label: label, stepId: step.id, kind: 'image', back: undefined, forward: undefined, toast: null };
    action.undo = function () {
      hideToast(action);
      swapImage(step, action, 'back', 'forward');
    };
    action.redo = function () { swapImage(step, action, 'forward', 'back'); };
    return action;
  }

  function hideToast(action) {
    if (action.toast) {
      bootstrap.Toast.getOrCreateInstance(action.toast[0]).hide();
      action.toast = null;
    }
  }

  /** Puts on the step what `action[to]` holds, and keeps in `action[from]` what brings back the screenshot it replaced. */
  function swapImage(step, action, to, from) {
    enqueue(function () {
      const token = action[to];
      if (step.deleted || token === undefined || (token === null && !step.image)) {
        if (token === undefined) {
          forget(function (a) { return a === action; });
        }

        return undefined;
      }

      const request = token === null
        ? send('DELETE', stepsUrl + '/' + step.id + '/image?rowVersion=' + encodeURIComponent(step.rowVersion))
        : send('POST', stepsUrl + '/' + step.id + '/image/restore', { token: token, rowVersion: step.rowVersion });
      return request.then(function (result) {
        rowVersionsFrom(result);
        showServerImage(step, result.step);
        action[from] = result.imageUndo || null;
        saving.error = null;
      }, function (xhr) {
        // Too late (an hour has passed), or the screenshot cannot come back: the action is dropped.
        forget(function (a) { return a === action; });
        return xhr.status === 409 ? block(t('Someone else changed this step while you were editing. Reload to see their changes.')) : fail(xhr);
      });
    });
  }

  /**
   * EDT-03 and EDT-10: a new screenshot for a step, uploaded, pasted, dropped or captured; it replaces the one the step
   * has. The server checks it (PRV-02, PRV-03) and answers with what brings back the previous one, so Undo can.
   */
  function uploadImage(step, file) {
    if (saving.blocked) {
      return;
    }

    if (IMAGE_TYPES.indexOf(file.type) < 0) {
      window.nabu.toast(t('Use a PNG, JPEG or WebP image.'), { variant: 'danger' });
      return;
    }

    const $text = step.$card.find('.step-dropzone-text');
    const replacing = !!step.image;
    const number = numberOf(step);
    const action = imageAction(replacing ? t('Replace the screenshot of step {0}', number) : t('Add a screenshot to step {0}', number), step);
    $text.text(t('Uploading…'));
    flushStep(step);
    record(action);
    enqueue(function () {
      const form = new FormData();
      form.append('image', file, file.name || 'pasted-image.png');
      form.append('rowVersion', step.rowVersion);
      return send('POST', stepsUrl + '/' + step.id + '/image', form).then(function (result) {
        rowVersionsFrom(result);
        step.image = { url: imageUrl(step, step.rowVersion), width: result.step.image.width, height: result.step.image.height };
        step.view = result.step.view || null;
        step.reviewDueUtc = result.step.reviewDueUtc || null;
        step.base = { instructionHtml: result.step.instructionHtml, view: step.view };
        saving.error = null;
        renderMedia(step);
        // ADR 0056: the step's earlier layers were drawn on the picture it no longer has.
        forget(function (a) { return a.stepId === step.id && a.kind === 'view'; });
        action.back = result.imageUndo || (replacing ? undefined : null);
        if (replacing && action.back) {
          action.toast = window.nabu.toast(t('The screenshot of step {0} was replaced.', number), {
            delay: UNDO_MS,
            actionText: t('Undo'),
            onAction: function () { undoAction(action); }
          });
        }
      }, function (xhr) {
        forget(function (a) { return a === action; });
        return xhr.status === 409 ? block(t('Someone else changed this step while you were editing. Reload to see their changes.')) : fail(xhr);
      }).finally(function () {
        $text.text(t('Paste or drop an image here, or'));
      });
    });
  }

  /** EDT-10: an image pasted in a step's text becomes its screenshot, or replaces the one it has (Undo brings it back). */
  function pasteIntoText(step, e) {
    const file = imageFrom(e.clipboardData);
    if (!file) {
      return;
    }

    e.preventDefault();
    e.stopPropagation();
    uploadImage(step, file);
  }

  // ---------------------------------------------------------------- structure (EDT-02, EDT-03)

  /** Adding or duplicating a row: undo deletes it, redo brings it back. */
  function added(label, step) {
    return {
      label: label,
      undo: function () { deleteStep(step, true); },
      redo: function () { restoreStep(step); }
    };
  }

  /** EDT-03, EDT-07 and EDT-08: adds a step, a section heading or a callout after `after` (first when null). */
  function insertStep(after, kind) {
    if (saving.blocked) {
      return;
    }

    if (visibleSteps().length >= data.maxSteps) {
      window.nabu.toast(t('A guide can have at most {0} steps.', data.maxSteps), { variant: 'danger' });
      return;
    }

    const body = { afterStepId: after ? after.id : null };
    if (kind === SECTION) {
      body.kind = SECTION;
      body.instructionHtml = paragraph(t('New section'));
    } else if (kind === CALLOUT) {
      body.kind = CALLOUT;
      body.calloutStyle = 'Tip';
    }

    enqueue(function () {
      return send('POST', stepsUrl, body).then(function (result) {
        const step = createStep(result.step);
        placeCard(step, result.steps);
        rowVersionsFrom(result);
        record(added(labelOf(step, t('Add step {0}', numberOf(step)), t('Add section heading'), t('Add callout')), step));
        if (step.kind === SECTION) {
          step.$card.find('.section-title').trigger('focus').trigger('select');
        } else {
          step.quill.focus();
        }
      }, function (xhr) {
        return xhr.status === 409 ? block(t('{0} Reload to see the guide as it is now.', problemTitle(xhr))) : fail(xhr);
      });
    });
  }

  function duplicateStep(step) {
    flushStep(step);
    enqueue(function () {
      return send('POST', stepsUrl + '/' + step.id + '/duplicate').then(function (result) {
        const copy = createStep(result.step);
        placeCard(copy, result.steps);
        rowVersionsFrom(result);
        record(added(labelOf(step, t('Duplicate step {0}', numberOf(step)), '', t('Duplicate callout')), copy));
        window.nabu.toast(step.kind === CALLOUT ? t('Callout duplicated.') : t('Step duplicated.'));
      }, fail);
    });
  }

  /**
   * EDT-02: deletes a step or heading; it can be restored for an hour. `quiet` is for undo and redo, which make no
   * new action and show no toast.
   */
  function deleteStep(step, quiet) {
    if (saving.blocked || step.deleted) {
      return;
    }

    flushStep(step);
    const message = labelOf(step, t('Step {0} deleted.', numberOf(step)), t('Section heading removed. Its steps stay.'), t('Callout deleted.'));
    const action = quiet ? null : {
      label: labelOf(step, t('Delete step {0}', numberOf(step)), t('Remove section heading'), t('Delete callout')),
      toast: null,
      undo: function () {
        // Undone from the history: the toast that offers it has nothing left to offer.
        if (action.toast) {
          bootstrap.Toast.getOrCreateInstance(action.toast[0]).hide();
        }

        restoreStep(step);
      },
      redo: function () { deleteStep(step, true); }
    };
    if (action) {
      record(action);
    }

    const next = step.$card[0].nextElementSibling;
    step.deleted = true;
    step.$card.detach();
    renumber();
    enqueue(function () {
      return send('DELETE', stepsUrl + '/' + step.id + '?rowVersion=' + encodeURIComponent(step.rowVersion)).then(function (result) {
        rowVersionsFrom(result);
        if (action) {
          action.toast = window.nabu.toast(message, {
            delay: UNDO_MS,
            actionText: t('Undo'),
            onAction: function () { undoAction(action); }
          });
        }
      }, function (xhr) {
        step.deleted = false;
        $list[0].insertBefore(step.$card[0], next && next.parentNode === $list[0] ? next : null);
        renumber();
        if (action) {
          forget(function (a) { return a === action; });
        }

        return xhr.status === 409 ? block(t('Someone else changed this step while you were editing. Reload to see their changes.')) : fail(xhr);
      });
    });
  }

  function restoreStep(step) {
    if (!step.deleted) {
      return;
    }

    enqueue(function () {
      return send('POST', stepsUrl + '/' + step.id + '/restore').then(function (result) {
        step.deleted = false;
        placeCard(step, result.steps);
        rowVersionsFrom(result);
      }, fail);
    });
  }

  function saveOrder() {
    renumber();
    enqueue(function () {
      const ids = visibleSteps().map(function (s) { return s.id; });
      return send('PUT', stepsUrl + '/order', { stepIds: ids }).then(rowVersionsFrom, function (xhr) {
        return xhr.status === 409 ? block(t('Someone else added or deleted steps in this guide. Reload to see their changes.')) : fail(xhr);
      });
    });
  }

  function visibleIds() {
    return visibleSteps().map(function (s) { return s.id; });
  }

  /** Records a move: undo and redo put the rows back in the order they had before or after it. */
  function recordOrder(label, before) {
    const after = visibleIds();
    if (before.join() === after.join()) {
      return;
    }

    record({
      label: label,
      undo: function () { applyOrder(before); },
      redo: function () { applyOrder(after); }
    });
  }

  /** Puts the rows in `ids` order (rows it does not name keep their place after them), and saves the order. */
  function applyOrder(ids) {
    const visible = visibleSteps();
    const ordered = ids.map(function (id) { return steps.get(id); })
      .filter(function (s) { return s && visible.indexOf(s) >= 0; });
    ordered.concat(visible.filter(function (s) { return ordered.indexOf(s) < 0; })).forEach(function (s) {
      $list[0].appendChild(s.$card[0]);
    });
    saveOrder();
  }

  /** Moves a row one place up or down. The row itself stays in the page, so it keeps the focus (EDT-13). */
  function move(step, offset) {
    const card = step.$card[0];
    const before = visibleIds();
    const label = labelOf(step, t('Move step {0}', numberOf(step)), t('Move section heading'), t('Move callout'));
    const passed = offset < 0 ? card.previousElementSibling : card.nextElementSibling;
    if (!passed) {
      return;
    }

    if (passed.hidden) {
      reveal(passed); // EDT-08: never move past a row the person cannot see
    }

    const shown = shownRows();
    if (offset < 0) {
      $list[0].insertBefore(passed, card.nextElementSibling);
    } else {
      $list[0].insertBefore(passed, card);
    }

    keepShown(shown.concat([card]));
    saveOrder();
    recordOrder(label, before);
    card.scrollIntoView({ block: 'nearest' });
  }

  /** EDT-08: a heading and the rows under it, up to the next heading. */
  function groupOf(section) {
    const cards = [section.$card[0]];
    let next = section.$card[0].nextElementSibling;
    while (next && !next.classList.contains('section-card')) {
      cards.push(next);
      next = next.nextElementSibling;
    }

    return cards;
  }

  /** EDT-08: moves a heading and its rows past the group before or after it. */
  function moveGroup(section, offset) {
    const cards = groupOf(section);
    let anchor;
    if (offset < 0) {
      let start = cards[0].previousElementSibling;
      if (!start) {
        return;
      }

      while (start.previousElementSibling && !start.classList.contains('section-card')) {
        start = start.previousElementSibling;
      }

      anchor = start;
    } else {
      let end = cards[cards.length - 1].nextElementSibling;
      if (!end) {
        return;
      }

      while (end.nextElementSibling && !end.nextElementSibling.classList.contains('section-card')) {
        end = end.nextElementSibling;
      }

      anchor = end.nextElementSibling;
    }

    const before = visibleIds();
    const shown = shownRows();
    cards.forEach(function (card) { $list[0].insertBefore(card, anchor); });
    keepShown(shown);
    saveOrder();
    recordOrder(t('Move section with its steps'), before);
    // The menu that was used has gone with the move; its button keeps the place for the keyboard.
    section.$card.find('[data-bs-toggle="dropdown"]').trigger('focus');
    cards[0].scrollIntoView({ block: 'nearest' });
  }

  // ---------------------------------------------------------------- merge, split, screenshots, other guides (EDT-09 to EDT-11)

  function nextRow(step) {
    const next = step.$card[0].nextElementSibling;
    return next ? steps.get(next.getAttribute('data-step-id')) : null;
  }

  /** Shows a step as the server answered for it (after a merge). */
  function applyServerStep(step, model) {
    setHtml(step.quill, model.instructionHtml);
    step.quill.history.clear();
    step.view = model.view || null;
    step.reviewDueUtc = model.reviewDueUtc || null;
    step.image = model.image ? { url: imageUrl(step, model.rowVersion), width: model.image.width, height: model.image.height } : null;
    step.base = { instructionHtml: model.instructionHtml, view: step.view };
    renderMedia(step);
  }

  // EDT-09: when both steps have a screenshot, the person chooses which one the merged step keeps.
  const mergeDialog = { modal: document.getElementById('merge-steps-dialog'), step: null };

  function chooseMerge(step) {
    const next = nextRow(step);
    if (saving.blocked || step.deleted || step.kind || !next || next.kind || !step.image || !next.image) {
      mergeNext(step);
      return;
    }

    mergeDialog.step = step;
    $('#merge-steps-this-image').attr('src', step.image.url);
    $('#merge-steps-next-image').attr('src', next.image.url);
    $('#merge-steps-this-label').text(t('The screenshot of step {0}', numberOf(step)));
    $('#merge-steps-next-label').text(t('The screenshot of step {0}', numberOf(next)));
    $('#merge-steps-dialog input[name="merge-keep"][value="this"]').prop('checked', true);
    bootstrap.Modal.getOrCreateInstance(mergeDialog.modal).show();
  }

  $('#merge-steps-confirm').on('click', function () {
    const step = mergeDialog.step;
    const keep = $('#merge-steps-dialog input[name="merge-keep"]:checked').val() === 'next' ? 'next' : 'this';
    mergeDialog.step = null;
    // The merge starts once the dialog has given the focus back, so the focus can then move to the step that stays.
    $(mergeDialog.modal).one('hidden.bs.modal', function () {
      if (step) {
        mergeNext(step, false, keep);
      }
    });
    bootstrap.Modal.getOrCreateInstance(mergeDialog.modal).hide();
  });

  /**
   * EDT-09: the next step's text joins this one's. Its screenshot comes along when this step has none; when both have
   * one, `keep` ('this' or 'next') says whose the merged step keeps, and with 'next' the next step is the one that stays.
   */
  function mergeNext(step, quiet, keep) {
    const next = nextRow(step);
    if (saving.blocked || step.deleted || step.kind || !next || next.kind) {
      if (!quiet) {
        window.nabu.toast(t('Only a step followed by another step can be merged with it.'), { variant: 'danger' });
      }

      return;
    }

    flushStep(step);
    flushStep(next);
    const keepNext = keep === 'next' && !!step.image && !!next.image;
    const kept = keepNext ? next : step;
    const gone = keepNext ? step : next;
    const before = quillHtml(kept.quill);
    const moved = !step.image && !!next.image;
    const action = quiet ? null : {
      label: t('Merge steps {0} and {1}', numberOf(step), numberOf(next)),
      undo: function () {
        restoreStep(gone);
        kept.text.set(before);
        if (moved) {
          removeImage(step, true);
        }
      },
      redo: function () { mergeNext(step, true, keepNext ? 'next' : 'this'); }
    };
    if (action) {
      record(action);
    }

    enqueue(function () {
      const body = { rowVersion: step.rowVersion, nextRowVersion: next.rowVersion, keepImage: keepNext ? 'next' : 'this' };
      return send('POST', stepsUrl + '/' + step.id + '/merge', body).then(function (result) {
        const focused = gone.$card[0].contains(document.activeElement);
        gone.deleted = true;
        gone.$card.detach();
        rowVersionsFrom(result);
        applyServerStep(kept, result.step);
        renumber();
        renderReview();
        if (focused) {
          kept.quill.focus();
        }

        saving.error = null;
      }, function (xhr) {
        if (action) {
          forget(function (a) { return a === action; });
        }

        return xhr.status === 409 ? block(t('Someone else changed these steps while you were editing. Reload to see their changes.')) : fail(xhr);
      });
    });
  }

  /** EDT-09: the text after the cursor becomes a new step after this one; the screenshot stays with the first part. */
  function splitStep(step) {
    const quill = step.quill;
    const index = step.lastIndex;
    const length = quill ? quill.getLength() : 0;
    if (saving.blocked || step.kind || index === undefined || index <= 0 || index >= length - 1) {
      window.nabu.toast(t('Click in the text where the step should be split, then choose Split at the cursor.'), { variant: 'danger' });
      return;
    }

    if (visibleSteps().length >= data.maxSteps) {
      window.nabu.toast(t('A guide can have at most {0} steps.', data.maxSteps), { variant: 'danger' });
      return;
    }

    flushStep(step);
    const whole = quillHtml(quill);
    const first = quill.getSemanticHTML(0, index).replace(/&nbsp;/g, ' ');
    const second = quill.getSemanticHTML(index, length - index).replace(/&nbsp;/g, ' ');
    enqueue(function () {
      // The new step first: if anything fails after it, the text is in both steps rather than lost.
      return send('POST', stepsUrl, { afterStepId: step.id, instructionHtml: second }).then(function (result) {
        const part = createStep(result.step);
        placeCard(part, result.steps);
        rowVersionsFrom(result);
        step.text.set(first);
        record({
          label: t('Split step {0}', numberOf(step)),
          undo: function () {
            deleteStep(part, true);
            step.text.set(whole);
          },
          redo: function () {
            restoreStep(part);
            step.text.set(first);
          }
        });
        part.quill.focus();
        part.quill.setSelection(0, 0);
      }, function (xhr) {
        return xhr.status === 409 ? block(t('{0} Reload to see the guide as it is now.', problemTitle(xhr))) : fail(xhr);
      });
    });
  }

  /**
   * EDT-10: takes the screenshot off a step. EDT-06 (ADR 0056, amended): Undo, and the toast's Undo, bring it back for
   * an hour; `quiet` is for undoing a merge, which records nothing.
   */
  function removeImage(step, quiet) {
    if (!step.image || saving.blocked) {
      return;
    }

    const number = numberOf(step);
    const action = quiet ? null : imageAction(t('Remove the screenshot of step {0}', number), step);
    if (action) {
      action.forward = null; // redo takes it off again
      record(action);
    }

    enqueue(function () {
      return send('DELETE', stepsUrl + '/' + step.id + '/image?rowVersion=' + encodeURIComponent(step.rowVersion)).then(function (result) {
        rowVersionsFrom(result);
        showServerImage(step, null);
        forget(function (a) { return a.stepId === step.id && a.kind === 'view'; });
        saving.error = null;
        if (action) {
          action.back = result.imageUndo || undefined;
          action.toast = window.nabu.toast(t('The screenshot of step {0} was removed.', number), {
            delay: UNDO_MS,
            actionText: t('Undo'),
            onAction: function () { undoAction(action); }
          });
        }
      }, function (xhr) {
        if (action) {
          forget(function (a) { return a === action; });
        }

        return xhr.status === 409 ? block(t('Someone else changed this step while you were editing. Reload to see their changes.')) : fail(xhr);
      });
    });
  }

  /**
   * EDT-10: a new screenshot through the browser's screen sharing. The browser asks what to share; one picture is
   * taken and sharing stops at once. The picture is uploaded like a pasted one, so it is checked for personal data.
   */
  async function takeScreenshot() {
    const stream = await navigator.mediaDevices.getDisplayMedia({ video: true, audio: false });
    try {
      const video = document.createElement('video');
      video.muted = true;
      video.playsInline = true;
      video.srcObject = stream;
      await video.play();
      if (!video.videoWidth) {
        await new Promise(function (resolve) { video.addEventListener('resize', resolve, { once: true }); });
      }

      const canvas = document.createElement('canvas');
      canvas.width = video.videoWidth;
      canvas.height = video.videoHeight;
      canvas.getContext('2d').drawImage(video, 0, 0);
      const blob = await new Promise(function (resolve) { canvas.toBlob(resolve, 'image/png'); });
      return new File([blob], 'screenshot.png', { type: 'image/png' });
    } finally {
      stream.getTracks().forEach(function (track) { track.stop(); });
    }
  }

  function captureImage(step) {
    if (saving.blocked || !canCapture) {
      return;
    }

    takeScreenshot().then(function (file) { uploadImage(step, file); }, function (error) {
      if (!error || error.name !== 'NotAllowedError') {
        window.nabu.toast(t('The screenshot could not be taken.'), { variant: 'danger' });
      }
    });
  }

  // ---------------------------------------------------------------- EDT-10 (ADR 0076): capture with the extension

  // The extension's bridge says it is here (and whether it is signed in to this server) when the page loads, and
  // again when asked. Messages count only from this window and this origin.
  const extension = { ready: false, signedIn: false, requests: new Map() };

  function toExtension(message) {
    window.postMessage($.extend({ source: 'nabu-page' }, message), window.location.origin);
  }

  window.addEventListener('message', function (event) {
    const message = event.data;
    if (event.source !== window || event.origin !== window.location.origin || !message || message.source !== 'nabu-extension') {
      return;
    }

    if (message.type === 'ready') {
      extension.ready = true;
      extension.signedIn = message.signedIn === true;
      return;
    }

    const request = typeof message.requestId === 'string' ? extension.requests.get(message.requestId) : undefined;
    if (!request) {
      return;
    }

    extension.requests.delete(message.requestId);
    if (message.type === 'capture-failed' && message.reason === 'cancelled') {
      return;
    }

    if (!request.step.$card[0].isConnected) {
      window.nabu.toast(t('The step was deleted, so the screenshot was not used.'));
      return;
    }

    const file = message.type === 'captured' && typeof message.image === 'string' && message.image.indexOf('data:image/png;base64,') === 0
      ? pngFile(message.image)
      : null;
    if (file) {
      // The same upload as a pasted picture: the server checks it for personal data (PRV-02, PRV-03).
      uploadImage(request.step, file);
    } else {
      window.nabu.toast(message.message || t('The extension could not take the screenshot.'), { variant: 'danger' });
    }
  });
  toExtension({ type: 'hello' });

  function pngFile(dataUrl) {
    try {
      const bytes = atob(dataUrl.slice(dataUrl.indexOf(',') + 1));
      const buffer = new Uint8Array(bytes.length);
      for (let i = 0; i < bytes.length; i++) {
        buffer[i] = bytes.charCodeAt(i);
      }

      return new File([buffer], 'screenshot.png', { type: 'image/png' });
    } catch (e) {
      return null;
    }
  }

  function extensionCapture(step) {
    if (saving.blocked) {
      return;
    }

    if (!extension.ready || !extension.signedIn) {
      $('#extension-missing').prop('hidden', extension.ready);
      $('#extension-signed-out').prop('hidden', !extension.ready);
      bootstrap.Modal.getOrCreateInstance(document.getElementById('extension-capture-dialog')).show();
      return;
    }

    // Sent during the click, so the extension knows a person asked; it then lets them choose the tab. The guide's
    // workspace names the redaction rules the extension captures with.
    const requestId = (window.crypto && window.crypto.randomUUID) ? window.crypto.randomUUID() : String(Date.now());
    extension.requests.set(requestId, { step: step });
    toExtension({ type: 'capture', requestId: requestId, workspaceId: $('#extension-capture-dialog').attr('data-workspace') || '', step: Number(numberOf(step)) });
  }

  // EDT-11: rows of another guide, copied after a row of this one.
  const insertDialog = { modal: document.getElementById('insert-steps-dialog'), after: null, guide: null, timer: null, search: 0 };

  function openInsertDialog(after) {
    if (saving.blocked) {
      return;
    }

    insertDialog.after = after;
    insertDialog.guide = null;
    $('#insert-steps-search').val('');
    $('#insert-steps-rows').prop('hidden', true);
    $('#insert-steps-list').empty();
    updateInsertButton();
    searchGuides('');
    bootstrap.Modal.getOrCreateInstance(insertDialog.modal).show();
  }

  function searchGuides(q) {
    const search = ++insertDialog.search;
    window.nabu.api('GET', '/api/v1/guides?pageSize=20' + (q ? '&q=' + encodeURIComponent(q) : '')).then(function (list) {
      if (search !== insertDialog.search) {
        return; // an older answer than the one shown
      }

      const $guides = $('#insert-steps-guides').empty();
      list.items.filter(function (g) { return g.id !== data.id; }).forEach(function (g) {
        $('<label class="list-group-item d-flex gap-2 align-items-center"></label>').append(
          $('<input type="radio" class="form-check-input flex-shrink-0 mt-0" name="insert-guide" />').val(g.id),
          $('<span class="flex-grow-1 text-truncate"></span>').text(g.title),
          $('<span class="small text-body-secondary flex-shrink-0"></span>').text(g.stepCount === 1 ? t('1 step') : t('{0} steps', g.stepCount))
        ).appendTo($guides);
      });
      if (!$guides.children().length) {
        $('<p class="text-body-secondary small mb-0"></p>').text(t('No other guide matches.')).appendTo($guides);
      }
    }, function () {
      window.nabu.toast(t('The guides could not be loaded.'), { variant: 'danger' });
    });
  }

  function updateInsertButton() {
    const count = $('#insert-steps-list input:checked').length;
    $('#insert-steps-confirm').prop('disabled', !insertDialog.guide || count === 0)
      .text(count === 1 ? t('Insert 1 step') : count > 1 ? t('Insert {0} steps', count) : t('Insert'));
  }

  $('#insert-steps-search').on('input', function () {
    const q = this.value.trim();
    clearTimeout(insertDialog.timer);
    insertDialog.timer = setTimeout(function () { searchGuides(q); }, 250);
  });

  $('#insert-steps-guides').on('change', 'input[name="insert-guide"]', function () {
    window.nabu.api('GET', '/api/v1/guides/' + encodeURIComponent(this.value)).then(function (guide) {
      insertDialog.guide = guide;
      const $rows = $('#insert-steps-list').empty();
      guide.steps.forEach(function (row) {
        const text = textOf(row.instructionHtml);
        const label = row.kind === SECTION ? t('Heading: {0}', text) : row.kind === CALLOUT ? t('Callout: {0}', text) : t('Step {0}: {1}', row.number, text);
        $('<label class="list-group-item d-flex gap-2"></label>').append(
          $('<input type="checkbox" class="form-check-input flex-shrink-0" checked />').val(row.id),
          $('<span class="text-break"></span>').text(label)
        ).appendTo($rows);
      });
      $('#insert-steps-rows').prop('hidden', guide.steps.length === 0);
      updateInsertButton();
    }, function () {
      window.nabu.toast(t('The guide could not be loaded.'), { variant: 'danger' });
    });
  });

  $('#insert-steps-list').on('change', 'input', updateInsertButton);

  $('#insert-steps-confirm').on('click', function () {
    const guide = insertDialog.guide;
    const after = insertDialog.after;
    const ids = $('#insert-steps-list input:checked').map(function () { return this.value; }).get();
    if (!guide || ids.length === 0) {
      return;
    }

    // EDT-11: the person reads this guide (they just chose it), so its copies name it.
    sourceTitles[guide.id] = guide.title;

    bootstrap.Modal.getOrCreateInstance(insertDialog.modal).hide();
    enqueue(function () {
      const body = { sourceGuideId: guide.id, stepIds: ids.length === guide.steps.length ? null : ids, afterStepId: after && !after.deleted ? after.id : null };
      return send('POST', stepsUrl + '/import', body).then(function (result) {
        const added = result.added.map(createStep);
        added.forEach(function (row) { placeCard(row, result.steps); });
        rowVersionsFrom(result);
        renderReview();
        record({
          label: t('Insert steps from “{0}”', guide.title),
          undo: function () { added.slice().reverse().forEach(function (row) { deleteStep(row, true); }); },
          redo: function () { added.forEach(restoreStep); }
        });
        window.nabu.toast(added.length === 1 ? t('1 step inserted.') : t('{0} steps inserted.', added.length));
      }, function (xhr) {
        return xhr.status === 409 ? block(t('{0} Reload to see the guide as it is now.', problemTitle(xhr))) : fail(xhr);
      });
    });
  });

  // ---------------------------------------------------------------- start

  $title.val(data.title);
  $guideStatus.val(data.status);
  guide.quill = makeQuill(document.getElementById('guide-description'), t('Add a description (optional)'), scheduleGuide);
  setHtml(guide.quill, data.descriptionHtml);
  guide.quill.root.setAttribute('aria-labelledby', 'guide-description-label');
  const titleField = field(
    function () { return normaliseTitle($title.val()) || guide.base.title; },
    function (title) {
      $title.val(title).removeClass('is-invalid');
      $('#guide-title-feedback').text('');
      scheduleGuide();
      flushGuide();
    },
    function () { return t('Edit the title'); });
  const descriptionField = field(
    function () { return quillHtml(guide.quill); },
    function (html) {
      setHtml(guide.quill, html);
      guide.quill.history.clear();
      scheduleGuide();
      flushGuide();
    },
    function () { return t('Edit the description'); });
  guide.quill.root.addEventListener('focusin', function () { beginEdit(descriptionField); });
  guide.quill.root.addEventListener('focusout', function () {
    endEdit(descriptionField);
    flushGuide();
  });
  guide.quill.on('selection-change', function (range) {
    if (!range) {
      flushGuide();
    }
  });

  data.steps.forEach(function (model) {
    $list.append(createStep(model).$card);
  });
  collapsed.forEach(function (id) {
    const row = steps.get(id);
    if (!row || row.kind !== SECTION) {
      collapsed.delete(id); // a heading removed since, here or elsewhere
    }
  });
  writeCollapsed();
  renumber();
  renderReview();

  $title.on('focus', function () {
    beginEdit(titleField);
  }).on('input', function () {
    const empty = normaliseTitle($title.val()) === '';
    $title.toggleClass('is-invalid', empty);
    $('#guide-title-feedback').text(empty ? t('Enter a title.') : '');
    if (!empty) {
      scheduleGuide();
    }
  }).on('blur', function () {
    endEdit(titleField);
    if (guide.dirty) {
      flushGuide();
    }
  }).on('keydown', function (e) {
    if (e.key === 'Enter') {
      e.preventDefault();
      $title.trigger('blur');
    }
  });

  /** Saves the status the list shows. */
  function saveStatus() {
    guide.dirty = true;
    const published = $guideStatus.val() === 'Published';
    flushGuide().then(function () {
      // PRV-07 (ADR 0043): publishing ends the review; show the screenshots once what was blurred is drawn into them.
      if (published && !saving.blocked && Array.from(steps.values()).some(isBlurred)) {
        return waitUntilFlattened(0);
      }

      return undefined;
    }).catch(function () { return undefined; });
  }

  function statusOption(value) {
    return $guideStatus.find('option').filter(function () { return this.value === value; });
  }

  /**
   * LIB-10 and EDT-06 (ADR 0056, amended): a change of status is an action. Undo puts back the status before it, unless
   * only a review can set that status (COL-04: In review and Published, in a folder that requires approvals). Blurs
   * that publishing drew into the screenshots stay drawn in (PRV-07).
   */
  function changeStatus(after) {
    const before = shownStatus === null ? guide.base.status : shownStatus;
    shownStatus = after;
    if (after !== before && !statusOption(before).prop('disabled')) {
      record({
        label: t('Change the status to {0}', statusOption(after).text()),
        undo: function () { setStatus(before); },
        redo: function () { setStatus(after); }
      });
    }

    saveStatus();
  }

  function setStatus(value) {
    if (saving.blocked) {
      return;
    }

    shownStatus = value;
    $guideStatus.val(value);
    saveStatus();
  }

  $guideStatus.on('change', function () { changeStatus(this.value); });

  $('#finish-review').on('click', finishReview);

  function lastRow() {
    const visible = visibleSteps();
    return visible.length ? visible[visible.length - 1] : null;
  }

  $('#add-step').on('click', function () { insertStep(lastRow()); });
  $('#add-section').on('click', function () { insertStep(lastRow(), SECTION); });
  $('#add-callout').on('click', function () { insertStep(lastRow(), CALLOUT); });
  $('#insert-from-guide').on('click', function () { openInsertDialog(lastRow()); });

  $list.on('click', '[data-action]', function (e) {
    const step = steps.get($(this).closest('.step-card').attr('data-step-id'));
    if (!step) {
      return;
    }

    switch ($(this).data('action')) {
      case 'duplicate': duplicateStep(step); break;
      case 'delete': deleteStep(step); break;
      case 'insert-below': insertStep(step); break;
      case 'insert-section-below': insertStep(step, SECTION); break;
      case 'insert-callout-below': insertStep(step, CALLOUT); break;
      case 'move-group-up': moveGroup(step, -1); break;
      case 'merge-next': chooseMerge(step); break;
      case 'split': splitStep(step); break;
      case 'remove-image': removeImage(step); break;
      case 'capture-image': captureImage(step); break;
      case 'extension-capture': extensionCapture(step); break;
      case 'insert-from-guide-below': openInsertDialog(step); break;
      case 'move-group-down': moveGroup(step, 1); break;
      case 'move-up': move(step, -1); break;
      case 'move-down': move(step, 1); break;
      case 'toggle-section': toggleSection(step); break;
      case 'edit-image': editImage(step); break;
      case 'toggle-suggested-crop': toggleSuggestedCrop(step); break;
      case 'replace-image':
      case 'choose-image':
        e.stopPropagation();
        step.$card.find('.step-file').trigger('click');
        break;
    }
  });

  $list.on('change', '.step-file', function () {
    const step = steps.get($(this).closest('.step-card').attr('data-step-id'));
    if (step && this.files && this.files[0]) {
      uploadImage(step, this.files[0]);
    }

    this.value = '';
  });

  // EDT-10: an image pasted on a step (its screenshot, its drop zone or its buttons) becomes its screenshot, replacing
  // the one it has; Undo brings that back. Pasted in its text, pasteIntoText takes it first.
  $list.on('paste', '.step-card', function (e) {
    const step = steps.get(this.getAttribute('data-step-id'));
    const file = imageFrom(e.originalEvent.clipboardData);
    if (step && !step.kind && !step.deleted && file && !isTyping(e.target)) {
      e.preventDefault();
      uploadImage(step, file);
    }
  });

  $list.on('keydown', '.step-dropzone', function (e) {
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      $(this).closest('.step-card').find('.step-file').trigger('click');
    }
  });

  $list.on('dragover', '.step-media', function (e) {
    const types = e.originalEvent.dataTransfer && e.originalEvent.dataTransfer.types;
    if (types && Array.prototype.indexOf.call(types, 'Files') >= 0) {
      e.preventDefault();
      $(this).addClass('is-dragover');
    }
  }).on('dragleave drop', '.step-media', function () {
    $(this).removeClass('is-dragover');
  }).on('drop', '.step-media', function (e) {
    const step = steps.get($(this).closest('.step-card').attr('data-step-id'));
    const file = imageFrom(e.originalEvent.dataTransfer);
    if (step && file) {
      e.preventDefault();
      uploadImage(step, file);
    }
  });

  let dragged = null;
  Sortable.create($list[0], {
    handle: '.step-handle',
    draggable: '.step-card',
    animation: window.nabu.reducedMotion() ? 0 : 150, // A11Y-06
    forceFallback: true,
    fallbackOnBody: true,
    onStart: function (e) {
      const step = steps.get(e.item.getAttribute('data-step-id'));
      dragged = { before: visibleIds(), shown: shownRows(), label: step ? labelOf(step, t('Move step {0}', numberOf(step)), t('Move section heading'), t('Move callout')) : t('Move a step') };
      if (step && step.kind === SECTION && collapsed.has(step.id)) {
        // EDT-08: a collapsed heading is dragged with the rows it hides, which go where it is dropped.
        dragged.rows = groupOf(step).slice(1);
        dragged.label = t('Move section with its steps');
      }
    },
    onEnd: function (e) {
      if (dragged && dragged.rows && dragged.rows.length && dragged.rows.indexOf(e.item.nextElementSibling) < 0) {
        const anchor = e.item.nextElementSibling;
        dragged.rows.forEach(function (card) { $list[0].insertBefore(card, anchor); });
      }

      if (dragged) {
        keepShown(dragged.shown);
      }

      if (e.oldIndex !== e.newIndex) {
        saveOrder();
        if (dragged) {
          recordOrder(dragged.label, dragged.before);
        }
      }

      dragged = null;
    }
  });

  // ---------------------------------------------------------------- keyboard shortcuts (EDT-13, ADR 0056)

  $('#undo').on('click', undo);
  $('#redo').on('click', redo);

  /** In a text box the browser and Quill keep their own keys (undo of typing, Option+arrows on a Mac). */
  function isTyping(target) {
    return $(target).closest('input, textarea, select, [contenteditable="true"]').length > 0;
  }

  /**
   * EDT-13 (ADR 0056, amended): the step actions' keys, one letter each, as the shortcuts list shows them. They act on
   * the row that has the focus (outside its text boxes), or add at the end when no row has it. The letters are the same
   * whatever the keyboard's language; on a keyboard without Latin letters, the key where the letter is on a US
   * keyboard works.
   */
  const rowKeys = {
    n: function (row) { insertStep(row || lastRow()); },
    h: function (row) { insertStep(row || lastRow(), SECTION); },
    c: function (row) { insertStep(row || lastRow(), CALLOUT); },
    i: function (row) { openInsertDialog(row || lastRow()); },
    d: function (row) {
      if (row && row.kind !== SECTION) {
        duplicateStep(row);
      }
    },
    m: function (row) {
      if (row && !row.kind) {
        chooseMerge(row);
      }
    },
    s: function (row) {
      if (row && !row.kind) {
        splitStep(row);
      }
    },
    e: function (row) {
      if (row && !row.kind) {
        editImage(row);
      }
    },
    z: function (row) {
      if (row && !row.kind) {
        toggleSuggestedCrop(row);
      }
    },
    r: function (row) {
      if (row && !row.kind && !saving.blocked) {
        row.$card.find('.step-file').trigger('click');
      }
    },
    t: function (row) {
      if (row && !row.kind) {
        captureImage(row);
      }
    },
    x: function (row) {
      if (row && !row.kind) {
        extensionCapture(row);
      }
    }
  };

  /** The letter of a key press: the character typed, or for a non-Latin layout, the key's place on a US keyboard. */
  function letterOf(e) {
    const key = e.key.length === 1 ? e.key.toLowerCase() : '';
    if (/^[a-z]$/.test(key)) {
      return key;
    }

    const code = /^Key([A-Z])$/.exec(e.code || '');
    return code && key && !/^[\x20-\x7e]$/.test(key) ? code[1].toLowerCase() : key;
  }

  /** The row of the list a key press happened in, if any. */
  function rowOf(target) {
    const row = steps.get($(target).closest('.step-card').attr('data-step-id'));
    return row && !row.deleted ? row : null;
  }

  /**
   * EDT-13: publish the guide, or (COL-04) open the review panel where it is sent for review when its folder requires
   * approvals. Publishing asks first; Undo puts the status back.
   */
  function publishShortcut() {
    if (saving.blocked) {
      return;
    }

    const review = document.getElementById('open-review');
    if (review) {
      review.click();
      return;
    }

    if ($guideStatus.val() === 'Published') {
      window.nabu.toast(t('This guide is already published.'));
      return;
    }

    window.nabu.confirm(t('Publish this guide? Everyone who can read it will see it.'), function () {
      $guideStatus.val('Published');
      changeStatus('Published');
    });
  }

  document.addEventListener('keydown', function (e) {
    if (e.defaultPrevented || e.isComposing || document.querySelector('.modal.show')) {
      return;
    }

    const command = isMac ? e.metaKey && !e.ctrlKey : e.ctrlKey && !e.metaKey;
    const key = e.key.length === 1 ? e.key.toLowerCase() : e.key;
    if (command && !e.altKey && !e.shiftKey && key === 's') {
      e.preventDefault();
      flushAll();
      return;
    }

    if (isTyping(e.target)) {
      return;
    }

    // Single keys only in the editor itself: not in the comments, history or other panels beside it.
    const inEditor = e.target === document.body || $(e.target).closest('#guide-editor').length > 0;
    const plain = !e.ctrlKey && !e.metaKey && !e.altKey && !e.shiftKey;
    if (command && e.shiftKey && !e.altKey && key === 'Enter') {
      e.preventDefault();
      publishShortcut();
      return;
    }

    if (inEditor && plain && !e.repeat && (key === 'Delete' || key === 'Backspace')) {
      const row = rowOf(e.target);
      if (row) {
        e.preventDefault();
        deleteStep(row);
      }

      return;
    }

    if (inEditor && plain && !e.repeat && Object.prototype.hasOwnProperty.call(rowKeys, letterOf(e))) {
      e.preventDefault();
      rowKeys[letterOf(e)](rowOf(e.target));
      return;
    }

    if (command && !e.altKey && key === 'z') {
      e.preventDefault();
      if (e.shiftKey) {
        redo();
      } else {
        undo();
      }
    } else if (command && !isMac && !e.altKey && !e.shiftKey && key === 'y') {
      e.preventDefault();
      redo();
    } else if (e.altKey && !e.ctrlKey && !e.metaKey && !e.shiftKey && (key === 'ArrowUp' || key === 'ArrowDown')) {
      const step = steps.get($(e.target).closest('.step-card').attr('data-step-id'));
      if (step && !step.deleted) {
        e.preventDefault();
        move(step, key === 'ArrowUp' ? -1 : 1);
      }
    } else if (key === '?' && !e.ctrlKey && !e.metaKey && !e.altKey) {
      e.preventDefault();
      bootstrap.Modal.getOrCreateInstance(document.getElementById('shortcuts-dialog')).show();
    }
  });

  // The shortcuts list says ⌘ on a Mac, where Ctrl+Y does nothing; it leaves out screen sharing where the browser has none.
  if (isMac) {
    $('#shortcuts-dialog kbd[data-command-key]').text(t('⌘'));
    $('#shortcuts-dialog [data-not-mac]').prop('hidden', true);
  }

  $('#shortcuts-dialog [data-needs-capture]').prop('hidden', !canCapture);

  $alert.on('click', '[data-action="reload"]', function () { window.location.reload(); });

  $('#view-guide').on('click', function (e) {
    e.preventDefault();
    const href = this.href;
    flushAll().then(function () { window.location.href = href; });
  });

  window.addEventListener('beforeunload', function (e) {
    if (hasUnsaved() && !saving.blocked) {
      flushAll();
      e.preventDefault();
      e.returnValue = '';
    }
  });

  document.addEventListener('visibilitychange', function () {
    if (document.visibilityState === 'hidden') {
      flushAll();
    }
  });

  /** COL-04: a review changed the guide's status (and so its row version): take them, so the next save is no conflict. */
  function guideChanged(change) {
    if (change.rowVersion) {
      guide.rowVersion = change.rowVersion;
    }

    if (change.status) {
      guide.base.status = change.status;
      shownStatus = change.status;
      $guideStatus.val(change.status);
    }
  }

  // EDT-12 (ADR 0057): the version history saves what is pending before it keeps or restores a version; COL-04's
  // reviews too, and they tell the editor when they changed the guide's status.
  window.nabu.editor = {
    flush: flushAll,
    hasUnsaved: hasUnsaved,
    guideChanged: guideChanged,

    // COL-04 (ADR 0074): what reviews.js tells the editor of the guide or page it is in.
    itemChanged: guideChanged
  };

  render();
  renderHistory();
})(jQuery);
