// PAG-01 to PAG-05 (ADR 0059): the page editor. Every change is saved through the page API as it is made: typing is
// debounced, everything else is sent at once. Saves go out one at a time, in the order they were made, and each answer
// carries the new row versions of the page and of its blocks (a new order changes them), so the editor never sends a
// stale one. When someone else saved first (409), the editor reads the page again: if what it was saving still holds
// what this editor last saw there, nobody else touched it and the save is retried; otherwise the person is asked to
// reload.
(function ($) {
  'use strict';

  const t = window.nabu.t;
  const richText = window.nabu.richText;

  const DEBOUNCE_MS = 800;
  // PageBlockKind and VideoProvider in the API.
  const HEADING = 'Heading';
  const TEXT = 'Text';
  const GUIDE = 'Guide';
  const VIDEO = 'Video';
  const IMAGE = 'Image';
  const FILE = 'File';
  const CALLOUT = 'Callout';
  const DIVIDER = 'Divider';
  const CALLOUT_ICONS = { Tip: 'bi-lightbulb', Note: 'bi-info-circle', Warning: 'bi-exclamation-triangle', Danger: 'bi-exclamation-octagon' };
  const UPLOAD = 'Upload';
  const YOUTUBE = 'YouTube';
  const IMAGE_TYPES = ['image/png', 'image/jpeg', 'image/webp'];
  const MEGABYTE = 1024 * 1024;

  const data = JSON.parse(document.getElementById('editor-data').textContent);
  const pageUrl = '/api/v1/pages/' + data.id;
  const blocksUrl = pageUrl + '/blocks';
  const guideTitles = data.guides || {};

  const $list = $('#block-list');
  const $status = $('#save-status');
  const $alert = $('#editor-alert');
  const $title = $('#page-title');
  const $announcer = $('#block-announcer');
  const blockTemplate = document.getElementById('block-template');

  /** The blocks by ID; the list holds their order. */
  const blocks = new Map();

  const page = { rowVersion: data.rowVersion, baseTitle: data.title, dirty: false, timer: null };
  const saving = { tail: Promise.resolve(), running: 0, error: null, retrying: false, blocked: false };

  /** Dragging blocks by their handle (SortableJS), off once saving stops. */
  let sortable = null;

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
    flushPage();
    blocks.forEach(function (block) {
      flushBlock(block);
    });
    return saving.tail;
  }

  // ---------------------------------------------------------------- status

  function hasUnsaved() {
    if (page.dirty || saving.running > 0) {
      return true;
    }

    for (const block of blocks.values()) {
      if (block.dirty) {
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
  function stop(message) {
    saving.blocked = true;
    $alert.find('.editor-alert-text').text(message);
    $alert.prop('hidden', false);
    $('#page-editor').find('[data-add], [data-add-below], [data-action]').not('[data-action="reload"]').prop('disabled', true);
    if (sortable) {
      sortable.option('disabled', true);
    }

    render();
  }

  function refuse(xhr) {
    saving.error = problemTitle(xhr);
    window.nabu.toast(saving.error, { variant: 'danger' });
    render();
  }

  /** Handles an error answer that is not a conflict. */
  function fail(xhr) {
    if (xhr.status === 404) {
      stop(t('This page or one of its blocks no longer exists. Reload to see the page as it is now.'));
    } else if (xhr.status === 403) {
      stop(t('You can no longer edit this page.'));
    } else {
      refuse(xhr);
    }
  }

  function announce(message) {
    $announcer.text('');
    setTimeout(function () { $announcer.text(message); }, 50);
  }

  // ---------------------------------------------------------------- versions and conflicts

  /** What a block holds on the server, to tell whether someone else changed it. */
  function snapshot(model) {
    return JSON.stringify([model.kind, model.html, model.text, model.level, model.guideId, model.guideVersion, model.calloutStyle, model.videoProvider, model.videoId, model.fileName, model.fileSize, model.width, model.height]);
  }

  /** Takes the row versions of an answer: every block's and the page's. */
  function takeVersions(result) {
    (result.blocks || []).forEach(function (model) {
      const block = blocks.get(model.id);
      if (block) {
        block.model.rowVersion = model.rowVersion;
      }
    });
    if (result.pageRowVersion) {
      page.rowVersion = result.pageRowVersion;
    }
  }

  /**
   * After a 409: reads the page again. When the block still holds what this editor last saw, only its place or the
   * page around it changed, so the save is retried with the new versions; otherwise the person is asked to reload.
   */
  function retryAfterConflict(block, retry) {
    return send('GET', pageUrl).then(function (current) {
      const model = current.blocks.filter(function (b) { return b.id === block.id; })[0];
      if (!model) {
        return stop(t('Someone else removed a block of this page while you were editing. Reload to see the page as it is now.'));
      }

      if (snapshot(model) !== block.base) {
        return stop(t('Someone else changed this page while you were editing. Reload to see their changes.'));
      }

      current.blocks.forEach(function (m) {
        const other = blocks.get(m.id);
        if (other && snapshot(m) === other.base) {
          other.model.rowVersion = m.rowVersion;
        }
      });
      return retry();
    }, fail);
  }

  // ---------------------------------------------------------------- the title

  function normalise(value) {
    return value.split(/\s+/).filter(Boolean).join(' ');
  }

  function schedulePage() {
    page.dirty = true;
    clearTimeout(page.timer);
    page.timer = setTimeout(flushPage, DEBOUNCE_MS);
    render();
  }

  function flushPage() {
    clearTimeout(page.timer);
    page.timer = null;
    if (!page.dirty) {
      return saving.tail;
    }

    const valid = normalise($title.val()).length > 0;
    $title.toggleClass('is-invalid', !valid);
    if (!valid) {
      return saving.tail;
    }

    page.dirty = false;
    return enqueue(function () { return savePage(false); });
  }

  function savePage(retried) {
    const title = normalise($title.val());
    if (!title) {
      return undefined;
    }

    return send('PATCH', pageUrl, { rowVersion: page.rowVersion, title: title }).then(function (result) {
      page.rowVersion = result.rowVersion;
      page.baseTitle = result.title;
      saving.error = null;
      document.title = t('Edit {0}', result.title) + ' · Nabu';
    }, function (xhr) {
      if (xhr.status === 409 && !retried) {
        // Every change to a block touches the page; only a new title from someone else stops this one.
        return send('GET', pageUrl).then(function (current) {
          if (current.title !== page.baseTitle) {
            return stop(t('Someone else renamed this page while you were editing. Reload to see their changes.'));
          }

          page.rowVersion = current.rowVersion;
          return savePage(true);
        }, fail);
      }

      return xhr.status === 409 ? stop(t('Someone else changed this page while you were editing. Reload to see their changes.')) : fail(xhr);
    });
  }

  // ---------------------------------------------------------------- blocks

  function scheduleBlock(block, now) {
    block.dirty = true;
    clearTimeout(block.timer);
    block.timer = setTimeout(function () { flushBlock(block); }, now ? 0 : DEBOUNCE_MS);
    render();
  }

  function flushBlock(block) {
    clearTimeout(block.timer);
    block.timer = null;
    if (!block.dirty || !blocks.has(block.id)) {
      return saving.tail;
    }

    if (block.valid && !block.valid()) {
      return saving.tail;
    }

    block.dirty = false;
    return enqueue(function () { return saveBlock(block, block.changes(), false); });
  }

  /** Saves `changes` to a block; the answer is the block as stored, which becomes what the editor last saw. */
  function saveBlock(block, changes, retried) {
    if (!blocks.has(block.id)) {
      return undefined; // removed meanwhile
    }

    return send('PATCH', blocksUrl + '/' + block.id, $.extend({ rowVersion: block.model.rowVersion }, changes)).then(function (result) {
      takeVersions(result);
      accept(block, result.block);
      saving.error = null;
    }, function (xhr) {
      if (xhr.status === 409 && !retried) {
        return retryAfterConflict(block, function () { return saveBlock(block, changes, true); });
      }

      if (xhr.status === 400) {
        return invalid(block, xhr);
      }

      return xhr.status === 409 ? stop(t('Someone else changed this page while you were editing. Reload to see their changes.')) : fail(xhr);
    });
  }

  /** The server refused a change: says why next to the field when the block has one, in a toast otherwise. */
  function invalid(block, xhr) {
    if (block.showError) {
      block.showError(problemTitle(xhr));
      saving.error = problemTitle(xhr);
      render();
    } else {
      refuse(xhr);
    }
  }

  /** Takes the block as the server stored it. Text being typed stays as it is; previews show the new file or video. */
  function accept(block, model) {
    if (!model) {
      return;
    }

    const typed = { html: block.model.html, text: block.model.text, level: block.model.level, calloutStyle: block.model.calloutStyle };
    block.model = $.extend({}, model, block.dirty ? typed : {});
    block.base = snapshot(model);
    if (block.refresh) {
      block.refresh();
    }
  }

  /** Builds a block's card from the templates of the page. */
  function renderBlock(model) {
    const body = document.getElementById('body-' + model.kind);
    const $card = $(blockTemplate.content.firstElementChild.cloneNode(true));
    $card.attr({ 'data-block-id': model.id, 'data-kind': model.kind });
    $card.find('.block-icon').addClass(body.dataset.icon);
    $card.find('.block-kind-text').text(body.dataset.label);
    $card.find('.block-body').append(body.content.cloneNode(true));
    const block = { id: model.id, model: model, base: snapshot(model), $card: $card, dirty: false, timer: null };
    blocks.set(model.id, block);
    kinds[model.kind](block);
    return block;
  }

  /** The caption of a video or file, or the alternative text of an image. */
  function caption(block) {
    const $caption = block.$card.find('.block-caption').val(block.model.text || '');
    $caption.on('input', function () { scheduleBlock(block); });
    block.changes = function () { return { text: normalise($caption.val()) }; };
  }

  /** The file, image or video a block shows, or what it is waiting for. */
  function preview(block) {
    const m = block.model;
    const filled = !!(m.fileUrl || m.videoUrl);
    const $preview = block.$card.find('.block-preview').empty();
    block.$card.find('.when-empty').prop('hidden', filled);
    block.$card.find('.when-filled').prop('hidden', !filled);
    if (m.kind === IMAGE && m.fileUrl) {
      $('<img class="img-fluid rounded border block-image" />').attr({ src: m.fileUrl, alt: m.text || '', width: m.width, height: m.height }).appendTo($preview);
    } else if (m.kind === FILE && m.fileUrl) {
      $('<p class="mb-0"></p>').append(
        $('<a class="link-body-emphasis" download></a>').attr('href', m.fileUrl).append($('<i class="bi bi-file-earmark me-1" aria-hidden="true"></i>'), document.createTextNode(m.fileName || '')),
        $('<span class="small text-body-secondary ms-2"></span>').text(size(m.fileSize || 0))
      ).appendTo($preview);
    } else if (m.kind === VIDEO && m.videoProvider === UPLOAD && m.fileUrl) {
      $('<video class="w-100 rounded border block-video" controls preload="metadata"></video>').attr('src', m.fileUrl).appendTo($preview);
    } else if (m.kind === VIDEO && m.videoUrl) {
      $('<p class="small mb-0"></p>').append(
        $('<i class="bi bi-play-btn me-1" aria-hidden="true"></i>'),
        document.createTextNode((m.videoProvider === YOUTUBE ? t('YouTube video:') : t('Vimeo video:')) + ' '),
        $('<a target="_blank" rel="noopener noreferrer"></a>').attr('href', m.videoUrl).text(m.videoUrl)
      ).appendTo($preview);
    } else {
      $('<p class="small text-body-secondary mb-0 block-empty"></p>')
        .text(m.kind === IMAGE ? t('No image yet: readers see nothing here until you choose one.') : m.kind === FILE ? t('No file yet: readers see nothing here until you choose one.') : t('No video yet: readers see nothing here until you add one.'))
        .appendTo($preview);
    }
  }

  /** A size in the person's numbers, as the server writes them (FileSizes). */
  function size(bytes) {
    const units = [t('{0} B'), t('{0} KB'), t('{0} MB'), t('{0} GB'), t('{0} TB')];
    let value = bytes;
    let unit = 0;
    while (value >= 1024 && unit < units.length - 1) {
      value /= 1024;
      unit++;
    }

    return units[unit].replace('{0}', window.nabu.formatNumber(value, { maximumFractionDigits: unit === 0 ? 0 : 1, minimumFractionDigits: unit === 0 ? 0 : 1 }));
  }

  /** Sends the chosen file of an image, file or video block. */
  function upload(block, file) {
    const kind = block.model.kind;
    const limit = kind === VIDEO ? data.maxVideoMegabytes : data.maxFileMegabytes;
    if (kind === IMAGE && IMAGE_TYPES.indexOf(file.type) < 0) {
      window.nabu.toast(t('Choose a PNG, JPEG or WebP image.'), { variant: 'danger' });
      return;
    }

    if (kind === VIDEO && file.type && file.type !== 'video/mp4') {
      window.nabu.toast(t('Upload the video as an MP4 file.'), { variant: 'danger' });
      return;
    }

    if (file.size > limit * MEGABYTE) {
      window.nabu.toast(kind === VIDEO ? t('A video can be at most {0} MB.', limit) : t('A file can be at most {0} MB.', limit), { variant: 'danger' });
      return;
    }

    block.$card.addClass('is-uploading');
    announce(t('Uploading {0}…', file.name));
    enqueue(function () { return sendFile(block, file, false); }).finally(function () {
      block.$card.removeClass('is-uploading');
    });
  }

  function sendFile(block, file, retried) {
    if (!blocks.has(block.id)) {
      return undefined;
    }

    const form = new FormData();
    form.append('file', file, file.name);
    form.append('rowVersion', block.model.rowVersion);
    return send('POST', blocksUrl + '/' + block.id + '/file', form).then(function (result) {
      takeVersions(result);
      accept(block, result.block);
      saving.error = null;
      announce(t('{0} uploaded.', file.name));
    }, function (xhr) {
      if (xhr.status === 409 && !retried) {
        return retryAfterConflict(block, function () { return sendFile(block, file, true); });
      }

      return xhr.status === 409 ? stop(t('Someone else changed this page while you were editing. Reload to see their changes.')) : fail(xhr);
    });
  }

  function showGuide(block) {
    const title = guideTitles[block.model.guideId];
    block.$card.find('.block-guide-title')
      .text(title || t('A guide you cannot see'))
      .toggleClass('text-body-secondary fw-normal', !title);
  }

  /** What each kind of block holds and how it is changed. */
  const kinds = {};

  kinds[HEADING] = function (block) {
    const $text = block.$card.find('.block-heading').val(block.model.text);
    const $level = block.$card.find('.block-level').val(String(block.model.level || 2));
    $text.on('input', function () { scheduleBlock(block); });
    $level.on('change', function () { scheduleBlock(block, true); });
    block.changes = function () { return { text: normalise($text.val()), level: parseInt($level.val(), 10) }; };
    block.valid = function () {
      const ok = normalise($text.val()).length > 0;
      $text.toggleClass('is-invalid', !ok);
      return ok;
    };
    block.focus = function () { $text.trigger('focus').trigger('select'); };
  };

  kinds[TEXT] = function (block) {
    block.quill = richText.create(block.$card.find('.block-editor')[0], t('Write here'), function () { scheduleBlock(block); });
    richText.setHtml(block.quill, block.model.html);
    block.quill.root.setAttribute('aria-label', t('Text'));
    block.changes = function () { return { html: richText.html(block.quill) }; };
    block.focus = function () { block.quill.focus(); };
  };

  // PAG-01 (ADR 0074): a callout's style is saved at once, its text as typed (as in the guide editor, EDT-07).
  kinds[CALLOUT] = function (block) {
    const $style = block.$card.find('.block-callout-style');
    function showStyle() {
      const style = block.model.calloutStyle || 'Tip';
      $style.val(style);
      block.$card.attr('data-callout-style', style);
      block.$card.find('.block-icon').attr('class', 'bi block-icon me-1 ' + (CALLOUT_ICONS[style] || CALLOUT_ICONS.Note));
    }

    showStyle();
    block.quill = richText.create(block.$card.find('.block-editor')[0], t('Write the callout'), function () { scheduleBlock(block); });
    richText.setHtml(block.quill, block.model.html);
    block.quill.root.setAttribute('aria-label', t('Callout text'));
    $style.on('change', function () {
      block.model.calloutStyle = $style.val();
      showStyle();
      scheduleBlock(block, true);
    });
    block.refresh = showStyle;
    block.changes = function () { return { html: richText.html(block.quill), calloutStyle: $style.val() }; };
    block.focus = function () { block.quill.focus(); };
  };

  kinds[DIVIDER] = function (block) {
    block.changes = function () { return {}; };
    block.focus = function () { block.$card.find('[data-action="delete"]').trigger('focus'); };
  };

  /**
   * PAG-03 (ADR 0074): the versions a guide block can be pinned to, read when the block shows a guide; "the guide as it
   * is now" (0) keeps it live. The choice is saved at once.
   */
  function showVersions(block) {
    const $select = block.$card.find('.block-guide-version');
    const guideId = block.model.guideId;
    const pinned = block.model.guideVersion || 0;
    if (!guideId || block.versionsOf === guideId) {
      $select.val(String(pinned));
      return;
    }

    block.versionsOf = guideId;
    $select.find('option').not('[value="0"]').remove();
    send('GET', pageUrl + '/guides/' + guideId + '/versions').then(function (versions) {
      (versions || []).forEach(function (version) {
        const label = t('Version {0}', window.nabu.formatNumber(version.number)) + (version.name ? ' · ' + version.name : '') + ' · ' + window.nabu.formatDateTime(version.createdUtc);
        $('<option>').val(String(version.number)).text(label).appendTo($select);
      });
      if (pinned && !$select.find('option[value="' + pinned + '"]').length) {
        $('<option>').val(String(pinned)).text(t('Version {0}', window.nabu.formatNumber(pinned))).appendTo($select);
      }

      $select.val(String(block.model.guideVersion || 0));
    }, function () { $select.val(String(block.model.guideVersion || 0)); });
  }

  kinds[GUIDE] = function (block) {
    const $version = block.$card.find('.block-guide-version');
    const id = 'block-version-' + block.id;
    $version.attr('id', id);
    block.$card.find('.block-guide-version-label').attr('for', id);
    showGuide(block);
    showVersions(block);
    $version.on('change', function () {
      enqueue(function () { return saveBlock(block, { guideVersion: parseInt($version.val(), 10) || 0 }, false); });
    });
    block.refresh = function () { showGuide(block); showVersions(block); };
    block.changes = function () { return { guideId: block.model.guideId }; };
    block.focus = function () { block.$card.find('[data-action="choose-guide"]').trigger('focus'); };
  };

  kinds[VIDEO] = function (block) {
    const $url = block.$card.find('.block-video-url').val(block.model.videoUrl || '');
    const $feedback = block.$card.find('.block-video-feedback');
    caption(block);
    preview(block);
    block.refresh = function () {
      preview(block);
      if (block.model.videoUrl) {
        $url.val(block.model.videoUrl);
      }
    };
    block.showError = function (message) {
      $url.addClass('is-invalid').attr('aria-invalid', 'true');
      $feedback.text(message).addClass('d-block');
    };
    block.setVideo = function () {
      const address = $url.val().trim();
      $url.removeClass('is-invalid').removeAttr('aria-invalid');
      $feedback.text('').removeClass('d-block');
      if (!address) {
        block.showError(t('Paste the address of a YouTube or Vimeo video, or upload an MP4 file.'));
        return;
      }

      enqueue(function () { return saveBlock(block, { videoUrl: address }, false); });
    };
    $url.on('keydown', function (e) {
      if (e.key === 'Enter') {
        e.preventDefault();
        block.setVideo();
      }
    });
    // PAG-02 (ADR 0074): a server that shows uploaded videos only has no address field.
    block.focus = function () { ($url.length ? $url : block.$card.find('[data-action="choose-file"]')).trigger('focus'); };
  };

  kinds[IMAGE] = function (block) {
    caption(block);
    preview(block);
    block.refresh = function () { preview(block); };
    block.focus = function () { block.$card.find('[data-action="choose-file"]').trigger('focus'); };
  };

  kinds[FILE] = kinds[IMAGE];

  // ---------------------------------------------------------------- adding, moving and removing blocks

  function lastId() {
    const $last = $list.children('.page-block').last();
    return $last.length ? $last.attr('data-block-id') : null;
  }

  /** Adds a block of `kind` after the block `afterId`, or at the end when it is null. */
  function addBlock(kind, afterId) {
    if (saving.blocked) {
      return;
    }

    if (blocks.size >= data.maxBlocks) {
      window.nabu.toast(t('A page has at most {0} blocks.', data.maxBlocks), { variant: 'danger' });
      return;
    }

    if (kind === GUIDE) {
      pickGuide(function (guide) { create(kind, afterId, { guideId: guide.id }, guide); });
    } else {
      create(kind, afterId, {});
    }
  }

  function create(kind, afterId, fields, guide) {
    enqueue(function () {
      const after = afterId && blocks.has(afterId) ? afterId : lastId();
      return send('POST', blocksUrl, $.extend({ kind: kind, afterBlockId: after }, fields)).then(function (result) {
        takeVersions(result);
        if (guide) {
          guideTitles[guide.id] = guide.title;
        }

        const block = renderBlock(result.block);
        if (after && blocks.has(after)) {
          blocks.get(after).$card.after(block.$card);
        } else {
          $list.prepend(block.$card);
        }

        update();
        block.focus();
        saving.error = null;
      }, fail);
    });
  }

  function removeBlock(block) {
    window.nabu.confirm(t('Delete this block? This cannot be undone.'), function () {
      clearTimeout(block.timer);
      block.dirty = false;
      enqueue(function () { return sendRemoval(block, false); });
    });
  }

  function sendRemoval(block, retried) {
    if (!blocks.has(block.id)) {
      return undefined;
    }

    return send('DELETE', blocksUrl + '/' + block.id + '?rowVersion=' + encodeURIComponent(block.model.rowVersion)).then(function (result) {
      takeVersions(result);
      forget(block);
      saving.error = null;
      announce(t('Block deleted.'));
    }, function (xhr) {
      if (xhr.status === 409 && !retried) {
        return retryAfterConflict(block, function () { return sendRemoval(block, true); });
      }

      return xhr.status === 409 ? stop(t('Someone else changed this page while you were editing. Reload to see their changes.')) : fail(xhr);
    });
  }

  /** Takes a removed block out of the editor and moves the focus to the block that took its place. */
  function forget(block) {
    const $card = block.$card;
    const hadFocus = $card[0].contains(document.activeElement);
    const $next = $card.next('.page-block').length ? $card.next('.page-block') : $card.prev('.page-block');
    blocks.delete(block.id);
    $card.remove();
    update();
    if (hadFocus) {
      ($next.length ? $next.find('[data-action="delete"]') : $('#add-blocks [data-add]').first()).trigger('focus');
    }
  }

  /** Moves a block one place up (-1) or down (+1), keeping the focus on the button that moved it. */
  function move(block, by, button) {
    const $card = block.$card;
    const $other = by < 0 ? $card.prev('.page-block') : $card.next('.page-block');
    if (!$other.length || saving.blocked) {
      return;
    }

    if (by < 0) {
      $card.insertBefore($other);
    } else {
      $card.insertAfter($other);
    }

    update();
    const $button = $(button);
    ($button.prop('disabled') ? $card.find('[data-action="' + (by < 0 ? 'move-down' : 'move-up') + '"]') : $button).trigger('focus');
    const cards = $list.children('.page-block');
    announce(t('Moved to place {0} of {1}.', cards.index($card) + 1, cards.length));
    saveOrder();
  }

  function saveOrder() {
    enqueue(function () {
      const ids = $list.children('.page-block').map(function () { return this.getAttribute('data-block-id'); }).get();
      return send('PUT', blocksUrl + '/order', { blockIds: ids }).then(function (result) {
        takeVersions(result);
        saving.error = null;
      }, function (xhr) {
        return xhr.status === 409 ? stop(t('Someone else added or removed blocks while you were editing. Reload to see the page as it is now.')) : fail(xhr);
      });
    });
  }

  /** The empty-page note, and the move buttons of the first and last blocks. */
  function update() {
    const $cards = $list.children('.page-block');
    $('#no-blocks').prop('hidden', $cards.length > 0);
    $cards.find('[data-action="move-up"], [data-action="move-down"]').prop('disabled', saving.blocked);
    $cards.first().find('[data-action="move-up"]').prop('disabled', true);
    $cards.last().find('[data-action="move-down"]').prop('disabled', true);
  }

  // ---------------------------------------------------------------- the guide picker (PAG-01, PAG-03)

  const picker = { modal: document.getElementById('guide-picker'), onChoose: null, chosen: null, timer: null, search: 0, returnTo: null };

  function pickGuide(onChoose) {
    picker.onChoose = onChoose;
    picker.chosen = null;
    picker.returnTo = document.activeElement;
    $('#guide-picker-search').val('');
    $('#guide-picker-confirm').prop('disabled', true);
    searchGuides('');
    bootstrap.Modal.getOrCreateInstance(picker.modal).show();
  }

  function searchGuides(q) {
    const search = ++picker.search;
    window.nabu.api('GET', '/api/v1/guides?pageSize=20' + (q ? '&q=' + encodeURIComponent(q) : '')).then(function (list) {
      if (search !== picker.search) {
        return; // an older answer than the one shown
      }

      const $guides = $('#guide-picker-list').empty();
      list.items.forEach(function (g) {
        $('<label class="list-group-item d-flex gap-2 align-items-center"></label>').append(
          $('<input type="radio" class="form-check-input flex-shrink-0 mt-0" name="picked-guide" />').val(g.id).attr('data-title', g.title),
          $('<span class="flex-grow-1 text-truncate"></span>').text(g.title),
          $('<span class="small text-body-secondary flex-shrink-0"></span>').text(g.stepCount === 1 ? t('1 step') : t('{0} steps', g.stepCount))
        ).appendTo($guides);
      });
      if (!list.items.length) {
        $('<p class="text-body-secondary small mb-0"></p>').text(t('No guide matches.')).appendTo($guides);
      }
    }, function () {
      window.nabu.toast(t('The guides could not be loaded.'), { variant: 'danger' });
    });
  }

  $('#guide-picker-search').on('input', function () {
    const q = this.value.trim();
    clearTimeout(picker.timer);
    picker.timer = setTimeout(function () { searchGuides(q); }, 250);
  });

  $('#guide-picker-list').on('change', 'input[name="picked-guide"]', function () {
    picker.chosen = { id: this.value, title: this.getAttribute('data-title') };
    $('#guide-picker-confirm').prop('disabled', false);
  });

  $('#guide-picker-confirm').on('click', function () {
    const chosen = picker.chosen;
    const onChoose = picker.onChoose;
    picker.onChoose = null;
    picker.returnTo = null; // the chosen guide's block takes the focus
    bootstrap.Modal.getOrCreateInstance(picker.modal).hide();
    if (chosen && onChoose) {
      onChoose(chosen);
    }
  });

  $(picker.modal).on('hidden.bs.modal', function () {
    if (picker.returnTo && document.body.contains(picker.returnTo)) {
      picker.returnTo.focus();
    }

    picker.returnTo = null;
  });

  // ---------------------------------------------------------------- events

  $title.val(data.title).on('input', schedulePage);

  $('#add-blocks').on('click', '[data-add]', function () {
    addBlock(this.getAttribute('data-add'), null);
  });

  $list.on('click', '[data-add-below]', function () {
    addBlock(this.getAttribute('data-add-below'), $(this).closest('.page-block').attr('data-block-id'));
  });

  $list.on('click', '[data-action]', function () {
    const block = blocks.get($(this).closest('.page-block').attr('data-block-id'));
    if (!block || saving.blocked) {
      return;
    }

    switch (this.getAttribute('data-action')) {
      case 'move-up':
        move(block, -1, this);
        break;
      case 'move-down':
        move(block, 1, this);
        break;
      case 'delete':
        removeBlock(block);
        break;
      case 'choose-guide':
        pickGuide(function (guide) {
          guideTitles[guide.id] = guide.title;
          enqueue(function () { return saveBlock(block, { guideId: guide.id }, false); });
          block.focus();
        });
        break;
      case 'set-video':
        block.setVideo();
        break;
      case 'choose-file':
        block.$card.find('.block-file').trigger('click');
        break;
    }
  });

  $list.on('change', '.block-file', function () {
    const block = blocks.get($(this).closest('.page-block').attr('data-block-id'));
    const file = this.files && this.files[0];
    this.value = '';
    if (block && file) {
      upload(block, file);
    }
  });

  // EDT-13: Alt+↑ and Alt+↓ move the block that holds the focus, outside text boxes.
  $list.on('keydown', function (e) {
    if (!e.altKey || (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') || $(e.target).closest('input, textarea, select, .ql-editor').length) {
      return;
    }

    const block = blocks.get($(e.target).closest('.page-block').attr('data-block-id'));
    if (block) {
      e.preventDefault();
      move(block, e.key === 'ArrowUp' ? -1 : 1, block.$card.find('[data-action="' + (e.key === 'ArrowUp' ? 'move-up' : 'move-down') + '"]')[0]);
    }
  });

  $(document).on('keydown', function (e) {
    if ((e.ctrlKey || e.metaKey) && !e.altKey && (e.key === 's' || e.key === 'S')) {
      e.preventDefault();
      flushAll();
    }
  });

  $alert.on('click', '[data-action="reload"]', function () {
    window.location.reload();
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

  // ---------------------------------------------------------------- start

  data.blocks.forEach(function (model) {
    $list.append(renderBlock(model).$card);
  });

  sortable = window.Sortable ? Sortable.create($list[0], {
    handle: '.block-handle',
    draggable: '.page-block',
    animation: window.nabu.reducedMotion() ? 0 : 150, // A11Y-06
    onEnd: function (e) {
      if (e.oldIndex !== e.newIndex) {
        update();
        saveOrder();
      }
    }
  }) : null;

  // EDT-12 and COL-04 for pages (ADR 0074): the status is saved in the same chain as the title, with the page's row
  // version, so neither sends a stale one.
  const $pageStatus = $('#page-status');
  let savedStatus = $pageStatus.val();
  $pageStatus.on('change', function () {
    const status = $pageStatus.val();
    enqueue(function () {
      return send('PATCH', pageUrl, { rowVersion: page.rowVersion, status: status }).then(function (result) {
        page.rowVersion = result.rowVersion;
        savedStatus = result.status;
        saving.error = null;
      }, function (xhr) {
        $pageStatus.val(savedStatus);
        return xhr.status === 409 ? stop(t('Someone else changed this page while you were editing. Reload to see their changes.')) : fail(xhr);
      });
    });
  });

  /**
   * COL-04 (ADR 0074): a review changed the page's status (and row version), so the next save is no conflict. While
   * the folder requires approvals, a review publishes the page: the status follows it.
   */
  function itemChanged(change) {
    if (change.rowVersion) {
      page.rowVersion = change.rowVersion;
    }

    if (change.status) {
      savedStatus = change.status;
      $pageStatus.val(change.status);
    }
  }

  /** For the history panel (page-history.js) and the review panel (reviews.js): saves pending changes first. */
  window.nabu.pageEditor = { flush: flushAll };
  window.nabu.editor = { flush: flushAll, itemChanged: itemChanged };

  update();
  render();
})(jQuery);
