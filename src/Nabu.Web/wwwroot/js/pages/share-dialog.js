// SHR-01, SHR-02, USR-05 and USR-06: the share dialog (Pages/Guides/_ShareDialog.cshtml). Loads who has access to the
// guide (access-editor.js) and its link when the dialog opens; every change is saved at once through the API.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};
  const t = window.nabu.t;

  const $dialog = $('#share-dialog');
  if ($dialog.length === 0) {
    return;
  }

  // ADR 0074: a guide's or a page's address under /api/v1.
  const base = $dialog.attr('data-url');
  const isPage = $dialog.attr('data-item-type') === 'Page';
  const $error = $('#share-error');
  const $linkAccess = $('#share-link-access');
  const $linkCreateGroup = $('#share-link-create-group');
  const $linkActive = $('#share-link-active');
  const $linkUrl = $('#share-link-url');
  const $linkHelp = $('#share-link-help');
  const $linkConfirm = $('#share-link-confirm');

  let link = null;
  let embedSites = 0;
  // ADM-03 and SHR-05 (ADR 0075): the workspace's rules for links, from the link's state.
  let requirePassword = false;
  let maxDays = null;

  function problem(xhr) {
    const body = xhr && xhr.responseJSON;
    if (body && body.errors) {
      const first = Object.keys(body.errors).map(function (k) { return body.errors[k][0]; }).filter(Boolean)[0];
      if (first) {
        return first;
      }
    }

    if (body && body.title) {
      return body.title;
    }

    return xhr && xhr.status === 0 ? t('You seem to be offline. Try again.') : t('Something went wrong. Try again.');
  }

  function showError(xhr) {
    $error.text(problem(xhr)).prop('hidden', false);
  }

  function clearError() {
    $error.prop('hidden', true).text('');
  }

  // Feedback stays inside the dialog: toasts sit beneath open dialogs (site.css).
  const $status = $('#share-status');
  let statusTimer = null;

  function notify(text) {
    clearTimeout(statusTimer);
    $status.text(text);
    statusTimer = setTimeout(function () { $status.text(''); }, 5000);
  }

  // People and teams (access-editor.js) ----------------------------------------------------------------------------

  const access = window.nabu.accessEditor({ prefix: 'share', notify: notify, showError: showError, clearError: clearError });

  // Link -----------------------------------------------------------------------------------------------------------

  /** A link read back from the database carries its UTC time without a zone, which a browser would take as local time. */
  function utc(value) {
    return /T[\d:.]+$/.test(value) ? value + 'Z' : value;
  }

  /** ADM-03: whether the link about to be made or opened to anyone needs the password the workspace asks for first. */
  function passwordFirst() {
    return requirePassword && $linkAccess.val() === 'Anyone' && (link === null || (link.access !== 'Anyone' && !link.hasPassword));
  }

  function renderLink() {
    const active = link !== null;
    $linkActive.prop('hidden', !active);
    $linkCreateGroup.prop('hidden', active);
    $linkConfirm.prop('hidden', true);
    $('#share-link-required-password').prop('hidden', !passwordFirst());
    $('#share-link-open').prop('hidden', !(passwordFirst() && active));
    if (isPage) {
      $linkHelp.text($linkAccess.val() === 'Anyone'
        ? t('Anyone with the link can read this page without signing in. Guides on it show only to people who can open them in Nabu.')
        : t('Members of this workspace can read the page after signing in, even if it is not shared with them.'));
    } else {
      $linkHelp.text($linkAccess.val() === 'Anyone'
        ? t('Anyone with the link can read this guide without signing in. Blurred areas stay unreadable, and the original screenshots are never shared.')
        : t('Members of this workspace can read the guide after signing in, even if it is not shared with them.'));
    }
    if (!active) {
      return;
    }

    $linkUrl.val(link.url || '');
    $('#share-link-url-group').prop('hidden', !link.url);
    $('#share-link-unreadable').prop('hidden', !!link.url);
    // L10N-06: in the person's culture and time zone, not the browser's.
    $('#share-link-meta').text(t('Created by {0} on {1}', link.createdBy, window.nabu.formatDateTime(utc(link.createdUtc))));

    // SHR-04: whether the link asks for a password (never what it is).
    $('#share-link-password').val('');
    $('#share-link-password-state').text(link.hasPassword
      ? t('Visitors must give the password. A new one replaces it, and visitors give the new one.')
      : t('Anyone who has the link can open it. With a password, they must also give it.'));
    $('#share-link-password-save').text(link.hasPassword ? t('Change password') : t('Set password'));
    $('#share-link-password-remove').prop('hidden', !link.hasPassword || (requirePassword && link.access === 'Anyone'));

    // SHR-05: the last day the link works, in the person's time zone.
    const $expires = $('#share-link-expires');
    if (link.expiresUtc) {
      const last = new Date(new Date(utc(link.expiresUtc)).getTime() - 1);
      $expires.val(localDate(last));
      $('#share-link-expiry-state').text(link.isExpired
        ? t('This link stopped working on {0}.', window.nabu.formatDate(last))
        : t('The link stops working after {0}.', window.nabu.formatDate(last)))
        .toggleClass('text-danger', !!link.isExpired);
    } else {
      $expires.val('');
      $('#share-link-expiry-state').text(t('The link works until it is turned off.')).removeClass('text-danger');
    }

    $('#share-link-expiry-remove').prop('disabled', !link.expiresUtc).prop('hidden', maxDays !== null);

    // SHR-05 (ADR 0075): the workspace's longest expiry, as the latest day the picker offers.
    if (maxDays !== null) {
      $expires.attr('max', localDate(new Date(Date.now() + maxDays * 86400000)));
      $('#share-link-expiry-policy').text(t('Links in this workspace work for at most {0} days.', maxDays)).prop('hidden', false);
    } else {
      $expires.removeAttr('max');
      $('#share-link-expiry-policy').text('').prop('hidden', true);
    }

    // SHR-06: the code other sites paste, for a link anyone can open without a password.
    $('#share-link-embed').prop('hidden', !link.embedUrl);
    if (link.embedUrl) {
      $('#share-link-embed-code').val('<iframe src="' + attribute(link.embedUrl) + '" title="' + attribute($dialog.attr('data-title')) + '" width="100%" height="640" loading="lazy"></iframe>');
      // SHR-06 (ADR 0075): the link's own sites, with the workspace's.
      const ownSites = link.embedSites || [];
      $('#share-link-embed-sites').val(ownSites.join('\n'));
      $('#share-link-embed-help').text(embedSites > 0 || ownSites.length > 0
        ? t('Only the sites listed below or by your workspace can show it.')
        : (isPage
          ? t('No site may show this page yet: list one below, or an admin lists them for every page in the workspace settings.')
          : t('No site may show this guide yet: list one below, or an admin lists them for every guide in the workspace settings.')));
    }
  }

  /** A value written into an HTML attribute of the embed code. */
  function attribute(value) {
    return String(value || '').split('&').join('&amp;').split('"').join('&quot;').split('<').join('&lt;').split('>').join('&gt;');
  }

  /** A day (yyyy-mm-dd) in the person's time zone (L10N-06), for a date input. */
  function localDate(value) {
    const parts = new Intl.DateTimeFormat('en-CA', { timeZone: window.nabu.timeZone, year: 'numeric', month: '2-digit', day: '2-digit' }).formatToParts(value);
    const part = function (type) { return parts.filter(function (p) { return p.type === type; })[0].value; };
    return part('year') + '-' + part('month') + '-' + part('day');
  }

  /** Changes the link's password or expiry; the answer is the link as it now is. */
  function protect(changes, done) {
    clearError();
    $('#share-link-protection').find('input, button').prop('disabled', true);
    return window.nabu.api('PUT', base + '/link', changes)
      .done(function (saved) {
        link = saved;
        renderLink();
        notify(done);
      })
      .fail(function (xhr) {
        showError(xhr);
        renderLink();
      })
      .always(function () {
        $('#share-link-protection').find('input, button').prop('disabled', false);
        $('#share-link-expiry-remove').prop('disabled', !(link && link.expiresUtc));
      });
  }

  $('#share-link-password-form').on('submit', function (e) {
    e.preventDefault();
    const $password = $('#share-link-password');
    const password = $password.val();
    const min = parseInt($password.attr('minlength'), 10);
    if (password.length < min) {
      showError({ responseJSON: { title: t('A link\'s password has {0} to {1} characters.', min, $password.attr('maxlength')) } });
      $('#share-link-password').trigger('focus');
      return;
    }

    protect({ password: password }, link && link.hasPassword ? t('Password changed. Visitors must give the new one.') : t('Password set. Visitors must give it to open the link.'));
  });

  $('#share-link-password-remove').on('click', function () {
    protect({ removePassword: true }, t('Password removed.'));
  });

  $('#share-link-expires').on('change', function () {
    if (this.value) {
      protect({ expiresOn: this.value }, t('Expiry saved.'));
    }
  });

  $('#share-link-embed-sites-form').on('submit', function (e) {
    e.preventDefault();
    const sites = String($('#share-link-embed-sites').val() || '').split(/[\s,;]+/).filter(Boolean);
    clearError();
    const $form = $(this).find('textarea, button').prop('disabled', true);
    window.nabu.api('PUT', base + '/link', { embedSites: sites })
      .done(function (saved) {
        link = saved;
        renderLink();
        notify(sites.length > 0 ? t('Sites saved.') : t('Only the sites your workspace lists can show it now.'));
      })
      .fail(showError)
      .always(function () { $form.prop('disabled', false); });
  });

  $('#share-link-expiry-remove').on('click', function () {
    protect({ removeExpiry: true }, t('The link now works until it is turned off.'));
  });

  function loadLink() {
    return window.nabu.api('GET', base + '/link').done(function (data) {
      link = data.link;
      embedSites = data.embedSites || 0;
      requirePassword = !!data.requirePublicLinkPassword;
      maxDays = typeof data.maxExpiryDays === 'number' ? data.maxExpiryDays : null;
      $linkAccess.val(link ? link.access : data.defaultAccess);
      renderLink();
    });
  }

  function saveLink() {
    clearError();
    const wanted = $linkAccess.val();
    // A11Y-02: the control in use is disabled while saving, which takes the focus away, and Create link then goes.
    // The focus comes back: to the new link's address (selected, ready to copy), or to the control that had it, so
    // people who use the keyboard keep their place in the dialog (and Esc still closes it).
    const had = document.activeElement;
    let created = false;
    const changes = { access: wanted };
    if (passwordFirst()) {
      const $password = $('#share-link-required-password-input');
      const min = parseInt($password.attr('minlength'), 10);
      if ($password.val().length < min) {
        showError({ responseJSON: { title: t('This workspace asks for a password on links that anyone can open. Choose one of {0} to {1} characters.', min, $password.attr('maxlength')) } });
        $password.trigger('focus');
        return $.Deferred().reject().promise();
      }

      changes.password = $password.val();
    }

    $linkAccess.prop('disabled', true);
    $('#share-link-create, #share-link-open').prop('disabled', true);
    return window.nabu.api('PUT', base + '/link', changes)
      .done(function (saved) {
        created = link === null;
        link = saved;
        $('#share-link-required-password-input').val('');
        renderLink();
        notify(created ? t('Link created.') : (saved.access === 'Anyone' ? t('Anyone with the link can now open it.') : t('Only workspace members can now open the link.')));
      })
      .fail(function (xhr) {
        $linkAccess.val(link ? link.access : wanted);
        showError(xhr);
      })
      .always(function () {
        $linkAccess.prop('disabled', false);
        $('#share-link-create, #share-link-open').prop('disabled', false);
        const lost = !document.activeElement || document.activeElement === document.body;
        if (!$dialog.hasClass('show') || !lost) {
          return;
        }

        if (created) {
          $linkUrl.trigger('focus');
        } else if (had && $(had).is(':visible')) {
          $(had).trigger('focus');
        }
      });
  }

  $('#share-link-create, #share-link-open').on('click', saveLink);

  $('#share-link-required-password-input').on('keydown', function (e) {
    if (e.key === 'Enter') {
      e.preventDefault();
      saveLink();
    }
  });

  $linkAccess.on('change', function () {
    if (link && passwordFirst()) {
      // ADM-03: the link opens to anyone once it has the password the workspace asks for ("Open to anyone").
      clearError();
      renderLink();
      $('#share-link-required-password-input').trigger('focus');
    } else if (link) {
      saveLink();
    } else {
      renderLink();
    }
  });

  $('#share-link-copy').on('click', function () {
    const url = $linkUrl.val();
    const copied = function () { notify(t('Link copied.')); };
    if (navigator.clipboard && window.isSecureContext) {
      navigator.clipboard.writeText(url).then(copied, function () { $linkUrl.trigger('select'); });
    } else {
      $linkUrl.trigger('select');
    }
  });

  $linkUrl.on('focus', function () { $(this).trigger('select'); });

  $('#share-link-embed-copy').on('click', function () {
    const code = $('#share-link-embed-code').val();
    const copied = function () { notify(t('Code copied.')); };
    if (navigator.clipboard && window.isSecureContext) {
      navigator.clipboard.writeText(code).then(copied, function () { $('#share-link-embed-code').trigger('select'); });
    } else {
      $('#share-link-embed-code').trigger('select');
    }
  });

  $('#share-link-embed-code').on('focus', function () { $(this).trigger('select'); });

  $('#share-link-revoke').on('click', function () {
    $linkConfirm.prop('hidden', false);
    $('#share-link-revoke-confirm').trigger('focus');
  });

  $('#share-link-revoke-cancel').on('click', function () {
    $linkConfirm.prop('hidden', true);
    $('#share-link-revoke').trigger('focus');
  });

  $('#share-link-revoke-confirm').on('click', function () {
    clearError();
    const $button = $(this).prop('disabled', true);
    window.nabu.api('DELETE', base + '/link')
      .done(function () {
        const access = link ? link.access : $linkAccess.val();
        link = null;
        $linkAccess.val(access);
        renderLink();
        notify(isPage ? t('Link revoked. It no longer opens the page.') : t('Link revoked. It no longer opens the guide.'));
      })
      .fail(showError)
      .always(function () { $button.prop('disabled', false); });
  });

  // Dialog ---------------------------------------------------------------------------------------------------------

  // data-ready marks a dialog that is loaded and fully shown: Bootstrap moves the focus into the dialog once its
  // fade-in ends, so typing before that would be interrupted.
  let loaded = null;
  let shown = null;

  $dialog.on('show.bs.modal', function () {
    clearError();
    $status.text('');
    $dialog.removeAttr('data-ready');
    shown = $.Deferred();
    loaded = $.when(access.open(base + '/access'), loadLink()).fail(showError);
    $.when(loaded, shown).done(function () { $dialog.attr('data-ready', 'true'); });
  }).on('shown.bs.modal', function () {
    shown.resolve();
  });
})(jQuery);
