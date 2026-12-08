// COL-06 (ADR 0041): the notification bell (Pages/Shared/_NotificationBell.cshtml), on every page of a signed-in person.
// The unread count is pushed over SignalR from /hubs/notifications and polled when the hub cannot connect; the menu
// loads the latest notifications each time it opens. Opening a notification (in the menu or on the notifications page)
// marks it read and goes to its item. SignalR's script is loaded only when the page has not loaded it already.
(function ($) {
  'use strict';

  const t = window.nabu.t;
  const base = '/api/v1/notifications';
  const pollEvery = 60000;
  const shown = 10;

  /** Marks one notification read. Sent with keepalive, so it completes while the browser opens the item. */
  function markRead(id) {
    if (!window.fetch) {
      return;
    }

    window.fetch(base + '/' + encodeURIComponent(id) + '/read', {
      method: 'POST',
      credentials: 'same-origin',
      keepalive: true,
      headers: { RequestVerificationToken: window.nabu.antiforgeryToken() }
    }).catch(function () { /* the next count from the server puts it right */ });
  }

  /** L10N-06: how long ago, in the person's language ("5 minutes ago"); the date once it is a week old. */
  function relative(value) {
    const date = new Date(value);
    const seconds = Math.round((date.getTime() - Date.now()) / 1000);
    const away = Math.abs(seconds);
    if (away >= 7 * 86400 || !window.Intl || !Intl.RelativeTimeFormat) {
      return new Intl.DateTimeFormat(window.nabu.culture, { dateStyle: 'medium', timeZone: window.nabu.timeZone }).format(date);
    }

    const format = new Intl.RelativeTimeFormat(window.nabu.culture, { numeric: 'auto' });
    if (away < 60) {
      return format.format(0, 'second');
    }

    if (away < 3600) {
      return format.format(Math.round(seconds / 60), 'minute');
    }

    return away < 86400 ? format.format(Math.round(seconds / 3600), 'hour') : format.format(Math.round(seconds / 86400), 'day');
  }

  function countText(count) {
    if (count === 0) {
      return t('No unread notifications');
    }

    return count === 1 ? t('1 unread notification') : t('{0} unread notifications', window.nabu.formatNumber(count));
  }

  // Opening a notification marks it read, wherever its link is (the menu, the notifications page).
  $(document).on('click auxclick', 'a.notification-link[data-notification-id]', function (event) {
    if (event.type === 'auxclick' && event.button !== 1) {
      return;
    }

    const $link = $(this);
    if ($link.attr('data-unread') === 'true') {
      markRead($link.attr('data-notification-id'));
      $link.attr('data-unread', 'false').find('.visually-hidden').remove();
      $link.closest('.notification-item').removeClass('is-unread');
      $(document).trigger('nabu:notification-read');
    }
  });

  $(function () {
    const $bell = $('#notification-bell');
    if (!$bell.length) {
      return;
    }

    const $button = $('#notification-bell-button');
    const $badge = $('#notification-badge');
    const $count = $('#notification-count-text');
    const $announcer = $('#notification-announcer');
    const $list = $('#notification-list');
    const $readAll = $('#notification-read-all');
    let unread = Number($bell.data('unread')) || 0;
    let open = false;
    let connected = false;
    let pollTimer = null;

    function setCount(count, announce) {
      const changed = count !== unread;
      unread = Math.max(0, count);
      $badge.text(unread > 99 ? '99+' : window.nabu.formatNumber(unread)).prop('hidden', unread === 0);
      $count.text(countText(unread));
      $readAll.prop('hidden', unread === 0);
      $bell.attr('data-unread', unread);
      if (announce && changed) {
        $announcer.text(countText(unread));
      }
    }

    function item(notification) {
      const isUnread = !notification.readUtc;
      const $item = $('<li class="notification-item"></li>').toggleClass('is-unread', isUnread);
      const $target = notification.url
        ? $('<a class="notification-link d-flex gap-2 px-3 py-2 text-body text-decoration-none"></a>').attr('href', notification.url)
        : $('<div class="d-flex gap-2 px-3 py-2"></div>');
      $target.attr('data-notification-id', notification.id).attr('data-unread', isUnread ? 'true' : 'false');
      $('<span class="notification-dot mt-2" aria-hidden="true"></span>').appendTo($target);
      const $text = $('<span class="d-block flex-grow-1 min-w-0"></span>').appendTo($target);
      if (isUnread) {
        $('<span class="visually-hidden"></span>').text(t('Unread:') + ' ').appendTo($text);
      }

      $('<span class="d-block notification-text"></span>').text(notification.text).appendTo($text);
      if (notification.excerpt) {
        $('<span class="d-block small text-body-secondary text-truncate notification-excerpt"></span>').text(notification.excerpt).appendTo($text);
      }

      $('<time class="d-block small text-body-secondary"></time>')
        .attr('datetime', notification.createdUtc)
        .attr('title', window.nabu.formatDateTime(notification.createdUtc))
        .text(relative(notification.createdUtc))
        .appendTo($text);
      return $item.append($target);
    }

    function load() {
      $('#notification-error').prop('hidden', true);
      return $.ajax({ url: base + '?pageSize=' + shown, dataType: 'json', cache: false })
        .done(function (page) {
          $list.empty();
          page.items.forEach(function (notification) { $list.append(item(notification)); });
          $('#notification-empty').prop('hidden', page.items.length > 0);
          setCount(page.unread, false);
        })
        .fail(function () { $('#notification-error').prop('hidden', false); })
        .always(function () { $('#notification-loading').prop('hidden', true); });
    }

    function refreshCount() {
      return $.ajax({ url: base + '/unread-count', dataType: 'json', cache: false }).done(function (data) {
        setCount(data.unread, true);
        if (open) {
          load();
        }
      });
    }

    /** Polls while the hub is not connected, so a blocked or broken connection never leaves the bell stale. */
    function poll() {
      window.clearTimeout(pollTimer);
      pollTimer = window.setTimeout(function () {
        if (connected) {
          return;
        }

        refreshCount().always(poll);
      }, pollEvery);
    }

    function connect() {
      const connection = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/notifications')
        .withAutomaticReconnect()
        .configureLogging(signalR.LogLevel.None)
        .build();
      connection.on('notificationsChanged', function (message) {
        setCount(message.unread, true);
        if (open) {
          load();
        }
      });
      connection.onreconnecting(function () { connected = false; poll(); });
      connection.onreconnected(function () { connected = true; refreshCount(); });
      connection.onclose(function () { connected = false; poll(); });
      connection.start().then(function () {
        connected = true;
        $bell.attr('data-connected', 'true');
      }, function () {
        connected = false;
        poll();
      });
    }

    /** SignalR's script, unless the page has loaded it for its own hub (the library, a guide). */
    function withSignalR(then) {
      if (window.signalR) {
        then();
        return;
      }

      const script = document.createElement('script');
      script.src = $bell.data('signalr-src');
      script.onload = function () {
        if (window.signalR) {
          then();
        } else {
          poll();
        }
      };
      script.onerror = poll;
      document.body.appendChild(script);
    }

    $bell.on('show.bs.dropdown', function () {
      open = true;
      load();
    }).on('hidden.bs.dropdown', function () {
      open = false;
    });

    // Opening one from the menu goes to it: close the menu (the item may be on this page).
    $list.on('click', 'a.notification-link', function () {
      bootstrap.Dropdown.getOrCreateInstance($button[0]).hide();
    });

    $(document).on('nabu:notification-read', function () {
      setCount(unread - 1, false);
    });

    $readAll.on('click', function () {
      $readAll.prop('disabled', true);
      window.nabu.api('POST', base + '/read-all')
        .done(function (data) {
          $list.find('.notification-item').removeClass('is-unread');
          $list.find('[data-unread]').attr('data-unread', 'false').find('.visually-hidden').remove();
          setCount(data.unread, true);
        })
        .always(function () { $readAll.prop('disabled', false); });
    });

    document.addEventListener('visibilitychange', function () {
      if (document.visibilityState === 'visible' && !connected) {
        refreshCount();
      }
    });

    withSignalR(connect);
  });
})(jQuery);
