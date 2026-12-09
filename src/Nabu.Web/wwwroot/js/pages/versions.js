// EDT-12 (ADR 0057): the version history of a guide, in a panel beside the editor. Versions come from the API, and
// every text in them is inserted as text. A comparison shows texts word by word (<del> and <ins>, whose meaning screen
// readers are told too) and the screenshots that changed as each side showed them. Restoring a version reloads the
// editor once it is done.
(function ($) {
  'use strict';

  const t = window.nabu.t;
  const $panel = $('#history-panel');
  if ($panel.length === 0) {
    return;
  }

  const guideId = $panel.attr('data-guide-id');
  const base = '/api/v1/guides/' + guideId + '/versions';
  const restoredKey = 'nabu.version-restored.' + guideId;
  const panel = bootstrap.Offcanvas.getOrCreateInstance($panel[0]);
  const compareDialog = bootstrap.Modal.getOrCreateInstance(document.getElementById('version-compare-dialog'));
  const restoreDialog = bootstrap.Modal.getOrCreateInstance(document.getElementById('version-restore-dialog'));
  const nameDialog = bootstrap.Modal.getOrCreateInstance(document.getElementById('version-name-dialog'));
  const $list = $('#version-list');
  const $announcer = $('#versions-announcer');
  let versions = [];
  let restoring = null;
  let naming = null;

  function announce(text) {
    $announcer.text('');
    window.setTimeout(function () { $announcer.text(text); }, 50);
  }

  function problemText(xhr) {
    const problem = xhr && xhr.responseJSON;
    return (problem && (problem.detail || problem.title)) || t('Something went wrong. Try again.');
  }

  /** Waits for the editor's pending saves, so a version has every change made so far. */
  function saved() {
    const editor = window.nabu.editor;
    return editor ? Promise.resolve(editor.flush()) : Promise.resolve();
  }

  function number(value) {
    return window.nabu.formatNumber(value);
  }

  function steps(count) {
    return count === 1 ? t('1 step') : t('{0} steps', number(count));
  }

  /** What a version is, as the list shows it. */
  function label(version) {
    if (version.name) {
      return version.name;
    }

    switch (version.kind) {
      case 'Published':
        return t('Published');
      case 'BeforeRestore':
        return t('Before restoring version {0}', number(version.restoredNumber));
      case 'Restored':
        return t('Restored version {0}', number(version.restoredNumber));
      case 'BeforeAiChange':
        return t('Before an AI suggestion was accepted');
      case 'Review':
        return t('Sent for review');
      default:
        return t('Kept automatically');
    }
  }

  function menuItem($menu, action, text) {
    $('<li></li>').append($('<button type="button" class="dropdown-item"></button>').attr('data-action', action).text(text)).appendTo($menu);
  }

  function render() {
    $list.empty().attr('aria-busy', 'false');
    $('#versions-empty').prop('hidden', versions.length > 0);
    versions.forEach(function (version, index) {
      const older = versions[index + 1];
      const $item = $('<li class="version-item card"></li>').attr('data-number', version.number);
      const $body = $('<div class="card-body p-2 d-flex justify-content-between align-items-start gap-2"></div>').appendTo($item);
      const $text = $('<div class="version-text"></div>').appendTo($body);
      $('<div class="fw-semibold text-break version-label"></div>')
        .text(t('Version {0}', number(version.number)) + ' · ' + label(version))
        .appendTo($text);
      const $details = $('<div class="small text-body-secondary"></div>').appendTo($text);
      $('<time></time>').attr('datetime', version.createdUtc).text(window.nabu.formatDateTime(version.createdUtc)).appendTo($details);
      $details.append(document.createTextNode((version.authorName ? ' · ' + version.authorName : '') + ' · ' + steps(version.stepCount)));

      const $actions = $('<div class="dropdown flex-shrink-0"></div>').appendTo($body);
      $('<button type="button" class="btn btn-sm btn-outline-secondary" data-bs-toggle="dropdown" aria-expanded="false"></button>')
        .attr('aria-label', t('Actions for version {0}', number(version.number)))
        .append('<i class="bi bi-three-dots" aria-hidden="true"></i>')
        .appendTo($actions);
      const $menu = $('<ul class="dropdown-menu dropdown-menu-end"></ul>').appendTo($actions);
      menuItem($menu, 'compare-now', t('Compare with now'));
      if (older) {
        $menu.find('[data-action="compare-now"]').closest('li').after(
          $('<li></li>').append($('<button type="button" class="dropdown-item" data-action="compare-older"></button>')
            .attr('data-older', older.number)
            .text(t('Compare with version {0}', number(older.number)))));
      }

      menuItem($menu, 'name', version.name ? t('Rename') : t('Name this version'));
      $('<li><hr class="dropdown-divider" /></li>').appendTo($menu);
      menuItem($menu, 'restore', t('Restore this version'));
      $list.append($item);
    });
  }

  function load() {
    $list.attr('aria-busy', 'true');
    return window.nabu.api('GET', base)
      .done(function (list) {
        versions = list;
        render();
      })
      .fail(function (xhr) {
        $list.attr('aria-busy', 'false');
        announce(problemText(xhr));
      });
  }

  function find(versionNumber) {
    return versions.find(function (v) { return v.number === versionNumber; });
  }

  // ---- opening the panel ---------------------------------------------------------------------------------------

  $('#open-history').on('click', function () {
    ['comments-panel', 'review-panel', 'ai-panel'].forEach(function (id) {
      const element = document.getElementById(id);
      const open = element && bootstrap.Offcanvas.getInstance(element);
      if (open) {
        open.hide();
      }
    });
    panel.toggle();
  });

  $panel.on('show.bs.offcanvas', load);

  // ---- saving and naming -----------------------------------------------------------------------------------------

  function invalid($input, $feedback, text) {
    $input.addClass('is-invalid');
    $feedback.text(text);
    $input.trigger('focus');
  }

  $('#version-save-form').on('submit', function (e) {
    e.preventDefault();
    const $input = $('#version-name');
    const $feedback = $('#version-name-feedback');
    const name = $input.val().trim();
    if (name.length === 0) {
      invalid($input, $feedback, t('Enter a name for the version.'));
      return;
    }

    const $button = $(this).find('[type="submit"]').prop('disabled', true);
    saved()
      .then(function () { return window.nabu.api('POST', base, { name: name }); })
      .then(function (version) {
        // The button was disabled while saving, which took the focus from it: give it back to the panel.
        $input.val('').removeClass('is-invalid').trigger('focus');
        announce(t('Version {0} saved as “{1}”.', number(version.number), version.name));
        return load();
      }, function (xhr) {
        invalid($input, $feedback, problemText(xhr));
      })
      .finally(function () { $button.prop('disabled', false); });
  });

  $('#version-save-form #version-name').on('input', function () {
    $(this).removeClass('is-invalid');
  });

  function openName(versionNumber) {
    const version = find(versionNumber);
    naming = versionNumber;
    $('#version-name-title').text(t('Name version {0}', number(versionNumber)));
    $('#version-rename').val(version && version.name ? version.name : '').removeClass('is-invalid');
    nameDialog.show();
  }

  $('#version-name-dialog').on('shown.bs.modal', function () {
    $('#version-rename').trigger('focus').trigger('select');
  });

  $('#version-name-form').on('submit', function (e) {
    e.preventDefault();
    const $input = $('#version-rename');
    const $feedback = $('#version-rename-feedback');
    const name = $input.val().trim();
    if (name.length === 0) {
      invalid($input, $feedback, t('Enter a name for the version.'));
      return;
    }

    window.nabu.api('PATCH', base + '/' + naming, { name: name })
      .done(function () {
        nameDialog.hide();
        announce(t('Version {0} named “{1}”.', number(naming), name));
        load();
      })
      .fail(function (xhr) { invalid($input, $feedback, problemText(xhr)); });
  });

  // ---- comparing ---------------------------------------------------------------------------------------------------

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

  function changed(list) {
    return list.some(function (span) { return span.kind !== 'Same'; });
  }

  function rowName(row) {
    const numberOf = row.afterNumber || row.beforeNumber;
    if (row.kind === 'Section') {
      return t('Heading');
    }

    if (row.kind === 'Callout') {
      return t('Callout');
    }

    return numberOf ? t('Step {0}', number(numberOf)) : t('Step');
  }

  const styleNames = {
    Tip: function () { return t('Tip'); },
    Note: function () { return t('Note'); },
    Warning: function () { return t('Warning'); },
    Danger: function () { return t('Danger'); }
  };

  const changeNames = {
    Added: function () { return t('Added'); },
    Removed: function () { return t('Removed'); },
    Moved: function () { return t('Moved'); },
    Changed: function () { return t('Changed'); },
    Same: function () { return t('Unchanged'); }
  };

  function figure(src, caption) {
    const $figure = $('<figure class="figure mb-0 version-diff-image"></figure>');
    const $img = $('<img class="figure-img img-fluid rounded border" loading="lazy" />').attr({ src: src, alt: caption });
    $img.on('error', function () {
      $img.replaceWith($('<div class="version-diff-missing rounded border text-body-secondary small p-3"></div>')
        .text(t('This screenshot cannot be shown: blurs were drawn into it later, or its file was removed.')));
    });
    return $figure.append($img).append($('<figcaption class="figure-caption"></figcaption>').text(caption));
  }

  function renderDiff(diff, beforeLabel, afterLabel) {
    const $body = $('#version-compare-body').empty();
    const changes = diff.rows.filter(function (row) { return row.change !== 'Same'; }).length;
    $('#version-compare-summary').text(!diff.changed
      ? t('No differences.')
      : (changes === 1 ? t('1 row changed.') : t('{0} rows changed.', number(changes))));

    function textBlock(title, list) {
      const $block = $('<section class="version-diff-row card card-body"></section>');
      $('<h3 class="h6"></h3>').text(title).appendTo($block);
      return $block.append($('<p class="mb-0"></p>').append(spans(list)));
    }

    if (changed(diff.title)) {
      $body.append(textBlock(t('Title'), diff.title));
    }

    if (changed(diff.description)) {
      $body.append(textBlock(t('Description'), diff.description));
    }

    diff.rows.forEach(function (row) {
      const $row = $('<section class="version-diff-row card card-body"></section>')
        .attr('data-change', row.change)
        .attr('data-row-id', row.id)
        .prop('hidden', row.change === 'Same' && !$('#version-compare-unchanged').prop('checked'));
      const $head = $('<div class="d-flex flex-wrap align-items-center gap-2 mb-1"></div>').appendTo($row);
      $('<h3 class="h6 mb-0"></h3>').text(rowName(row)).appendTo($head);
      $('<span class="badge"></span>').addClass('diff-badge-' + row.change.toLowerCase()).text(changeNames[row.change]()).appendTo($head);
      if (row.change === 'Moved' && row.beforeNumber && row.afterNumber) {
        $('<span class="small text-body-secondary"></span>').text(t('was step {0}', number(row.beforeNumber))).appendTo($head);
      }

      $('<p class="mb-1"></p>').append(spans(row.text)).appendTo($row);
      const notes = [];
      if (row.formattingChanged) {
        notes.push(t('The formatting changed.'));
      }

      if (row.imageChanged) {
        notes.push(row.beforeImage && row.afterImage ? t('The screenshot was replaced.') : (row.afterImage ? t('A screenshot was added.') : t('The screenshot was removed.')));
      } else if (row.layersChanged) {
        notes.push(t('The highlight, crop, blurs or annotations changed.'));
      }

      if (row.beforeStyle && row.afterStyle && row.beforeStyle !== row.afterStyle) {
        notes.push(t('The callout changed from {0} to {1}.', styleNames[row.beforeStyle](), styleNames[row.afterStyle]()));
      }

      if (notes.length > 0) {
        $('<p class="small text-body-secondary mb-1"></p>').text(notes.join(' ')).appendTo($row);
      }

      if (row.beforeImage || row.afterImage) {
        const $images = $('<div class="row g-3"></div>').appendTo($row);
        if (row.beforeImage) {
          $('<div class="col-md-6"></div>').append(figure(row.beforeImage, beforeLabel)).appendTo($images);
        }

        if (row.afterImage) {
          $('<div class="col-md-6"></div>').append(figure(row.afterImage, afterLabel)).appendTo($images);
        }
      }

      $body.append($row);
    });
  }

  function compare(older, newer) {
    const url = base + '/' + older + '/diff' + (newer ? '?with=' + newer : '');
    const olderLabel = t('Version {0}', number(older));
    const newerLabel = newer ? t('Version {0}', number(newer)) : t('Now');
    $('#version-compare-title').text(newer
      ? t('Version {0} compared with version {1}', number(older), number(newer))
      : t('Version {0} compared with the guide now', number(older)));
    $('#version-compare-summary').text(t('Loading…'));
    $('#version-compare-body').empty();
    $('#version-compare-restore')
      .attr('data-number', older)
      .text(t('Restore version {0}', number(older)))
      .prop('hidden', Boolean(newer));
    compareDialog.show();
    saved()
      .then(function () { return window.nabu.api('GET', url); })
      .then(function (diff) { renderDiff(diff, olderLabel, newerLabel); }, function (xhr) { $('#version-compare-summary').text(problemText(xhr)); });
  }

  $('#version-compare-unchanged').on('change', function () {
    const show = this.checked;
    $('#version-compare-body [data-change="Same"]').prop('hidden', !show);
  });

  // ---- restoring ---------------------------------------------------------------------------------------------------

  function openRestore(versionNumber) {
    restoring = versionNumber;
    $('#version-restore-title').text(t('Restore version {0}?', number(versionNumber)));
    $('#version-restore-error').prop('hidden', true).text('');
    compareDialog.hide();
    restoreDialog.show();
  }

  $('#version-compare-restore').on('click', function () {
    openRestore(Number($(this).attr('data-number')));
  });

  $('#version-restore-confirm').on('click', function () {
    const $button = $(this).prop('disabled', true);
    saved()
      .then(function () { return window.nabu.api('POST', base + '/' + restoring + '/restore'); })
      .then(function (result) {
        window.sessionStorage.setItem(restoredKey, JSON.stringify(result));
        window.location.reload();
      }, function (xhr) {
        $('#version-restore-error').text(problemText(xhr)).prop('hidden', false);
        $button.prop('disabled', false);
      });
  });

  // After the reload: say what the restore did.
  const restored = window.sessionStorage.getItem(restoredKey);
  if (restored) {
    window.sessionStorage.removeItem(restoredKey);
    try {
      const result = JSON.parse(restored);
      let text = t('Version {0} restored. The guide as it was before is kept as a version.', number(result.number));
      if (result.keptImages > 0) {
        text += ' ' + (result.keptImages === 1
          ? t('1 step kept its screenshot: blurs were drawn into the one in the version since, or its file was removed.')
          : t('{0} steps kept their screenshot: blurs were drawn into the ones in the version since, or their files were removed.', number(result.keptImages)));
      }

      $('#version-restored-text').text(text);
      $('#version-restored').prop('hidden', false);
    } catch (e) {
      // Nothing to say.
    }
  }

  // COL-04: the review panel compares the version under review with the one readers see.
  window.nabu.versions = { compare: compare };

  $list.on('click', '[data-action]', function () {
    const versionNumber = Number($(this).closest('.version-item').attr('data-number'));
    switch ($(this).attr('data-action')) {
      case 'compare-now':
        compare(versionNumber, null);
        break;
      case 'compare-older':
        compare(Number($(this).attr('data-older')), versionNumber);
        break;
      case 'name':
        openName(versionNumber);
        break;
      case 'restore':
        openRestore(versionNumber);
        break;
    }
  });
})(jQuery);
