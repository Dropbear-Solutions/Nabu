// Nabu shared client helpers (jQuery). No inline scripts: pages load their own files from wwwroot/js.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};

  /*
   * NFR-09 (ADR 0073): the Content Security Policy has base-uri 'none'. Given no document to parse into,
   * jQuery.parseHTML makes a scratch one and adds a <base> element to it, which that policy refuses (with an error in
   * the console). The library's live results and jsTree call it so; they get a scratch document without a <base>
   * instead. The parsed HTML stays inert (nothing loads or runs) until it is put into the page, as before.
   */
  const parseHtml = $.parseHTML;
  $.parseHTML = function (data, context, keepScripts) {
    if (typeof context === 'boolean') {
      keepScripts = context;
      context = null;
    }

    return parseHtml.call(this, data, context || document.implementation.createHTMLDocument(''), keepScripts);
  };

  /**
   * L10N-01 (ADR 0029): the text for an English key in the page's language, from the strings script the layout loads
   * (/i18n/{culture}.js); the key itself when there is no translation. {0}, {1}… are replaced by the arguments.
   */
  window.nabu.t = function (key) {
    const strings = window.nabu.strings || {};
    const text = Object.prototype.hasOwnProperty.call(strings, key) ? strings[key] : key;
    const args = Array.prototype.slice.call(arguments, 1);
    return args.length === 0 ? text : text.replace(/\{(\d+)\}/g, function (match, index) {
      return index < args.length ? String(args[index]) : match;
    });
  };

  const t = window.nabu.t;
  const root = document.documentElement;

  /** L10N-06: the person's culture (formats) and time zone, from the html element. */
  window.nabu.culture = root.dataset.culture || root.lang || 'en';
  window.nabu.timeZone = root.dataset.timeZone || 'UTC';

  /** L10N-06: a date and time in the person's culture and time zone. */
  window.nabu.formatDateTime = function (value, options) {
    const settings = $.extend({ dateStyle: 'medium', timeStyle: 'short', timeZone: window.nabu.timeZone }, options);
    return new Intl.DateTimeFormat(window.nabu.culture, settings).format(value instanceof Date ? value : new Date(value));
  };

  /** L10N-06: a day (no time) in the person's culture and time zone. */
  window.nabu.formatDate = function (value) {
    return new Intl.DateTimeFormat(window.nabu.culture, { dateStyle: 'medium', timeZone: window.nabu.timeZone }).format(value instanceof Date ? value : new Date(value));
  };

  /** L10N-06: a number in the person's culture. */
  window.nabu.formatNumber = function (value, options) {
    return new Intl.NumberFormat(window.nabu.culture, options).format(value);
  };

  /** A11Y-06: whether the person asked their system for less motion; scripts then animate nothing. */
  window.nabu.reducedMotion = function () {
    return window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  };

  /** Shows a Bootstrap toast. Returns the toast element. */
  window.nabu.toast = function (message, options) {
    const settings = $.extend({ delay: 5000, actionText: null, onAction: null, variant: 'dark' }, options);
    const $toast = $('<div class="toast align-items-center border-0" role="status" aria-live="polite" aria-atomic="true"></div>')
      .addClass('text-bg-' + settings.variant);
    const $flex = $('<div class="d-flex"></div>').appendTo($toast);
    $('<div class="toast-body"></div>').text(message).appendTo($flex);
    if (settings.actionText) {
      $('<button type="button" class="btn btn-sm btn-light me-2 my-auto"></button>')
        .text(settings.actionText)
        .on('click', function () {
          settings.onAction && settings.onAction();
          bootstrap.Toast.getOrCreateInstance($toast[0]).hide();
        })
        .appendTo($flex);
    }
    $('<button type="button" class="btn-close btn-close-white me-2 m-auto" data-bs-dismiss="toast"></button>').attr('aria-label', t('Close')).appendTo($flex);
    $('#toast-container').append($toast);
    $toast.on('hidden.bs.toast', function () { $toast.remove(); });
    bootstrap.Toast.getOrCreateInstance($toast[0], { delay: settings.delay }).show();
    return $toast;
  };

  /** Antiforgery token for cookie-authenticated API calls (SEC-14). */
  window.nabu.antiforgeryToken = function () {
    return $('meta[name="request-verification-token"]').attr('content') || $('input[name="__RequestVerificationToken"]').first().val();
  };

  /**
   * USR-11 (ADR 0034): API calls act on the workspace of the page they come from (named in the X-Nabu-Workspace
   * header), not on whichever workspace the person opened last, perhaps in another tab.
   */
  const workspaceId = $('meta[name="nabu-workspace"]').attr('content');
  if (workspaceId) {
    $.ajaxPrefilter(function (options, originalOptions, xhr) {
      const target = new URL(options.url, window.location.href);
      if (target.origin === window.location.origin && target.pathname.indexOf('/api/') === 0) {
        xhr.setRequestHeader('X-Nabu-Workspace', workspaceId);
      }
    });
  }

  /** JSON API helper: sends the antiforgery header and parses Problem Details errors. */
  window.nabu.api = function (method, url, body, extraHeaders) {
    const headers = $.extend({ RequestVerificationToken: window.nabu.antiforgeryToken() }, extraHeaders || {});
    return $.ajax({
      method: method,
      url: url,
      headers: headers,
      contentType: body === undefined || body instanceof FormData ? false : 'application/json',
      processData: !(body instanceof FormData),
      data: body === undefined ? undefined : (body instanceof FormData ? body : JSON.stringify(body)),
      dataType: 'json'
    });
  };

  /** Forms with data-confirm="question" ask in a Bootstrap dialog before submitting. */
  function confirmDialog(message, onConfirm) {
    const $modal = $(
      '<div class="modal fade" tabindex="-1" aria-modal="true" role="dialog">' +
      '<div class="modal-dialog"><div class="modal-content">' +
      '<div class="modal-body"></div>' +
      '<div class="modal-footer">' +
      '<button type="button" class="btn btn-outline-secondary" data-bs-dismiss="modal"></button>' +
      '<button type="button" class="btn btn-danger" data-confirm-ok></button>' +
      '</div></div></div></div>');
    $modal.find('.modal-body').text(message);
    $modal.find('[data-bs-dismiss="modal"]').text(t('Cancel'));
    $modal.find('[data-confirm-ok]').text(t('Confirm'));
    $modal.find('[data-confirm-ok]').on('click', function () {
      bootstrap.Modal.getInstance($modal[0]).hide();
      onConfirm();
    });
    $modal.on('hidden.bs.modal', function () { $modal.remove(); });
    $('body').append($modal);
    bootstrap.Modal.getOrCreateInstance($modal[0]).show();
  }

  /** Asks a yes/no question in a Bootstrap dialog; scripts use it before destructive API calls. */
  window.nabu.confirm = confirmDialog;

  $(document).on('submit', 'form[data-confirm]', function (event) {
    const form = this;
    if (form.dataset.confirmed === 'true') {
      return;
    }
    event.preventDefault();
    confirmDialog(form.dataset.confirm, function () {
      form.dataset.confirmed = 'true';
      form.requestSubmit ? form.requestSubmit() : form.submit();
    });
  });

  /** Forms with data-auto-submit submit when a select changes; their fallback button is hidden. */
  $(function () {
    $('form[data-auto-submit]').each(function () {
      const $form = $(this);
      $form.find('[data-auto-submit-button]').addClass('visually-hidden');
      $form.find('select').on('change', function () { $form.trigger('submit'); });
    });
  });
})(jQuery);
