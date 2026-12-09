// LIB-03: the library's folder tree and folder commands. The server renders the tree as nested links (which work
// without JavaScript); jsTree turns them into a tree with keyboard support, and folders the person manages can be
// dragged onto others. Guides the person manages can be dragged from the results onto a folder. Every change goes
// through the folder API, which checks the person's permissions again, and the page then reloads to show the result.
(function ($) {
  'use strict';

  const t = window.nabu.t;
  const PENDING_TOAST = 'nabu.library.toast';

  // USR-11 (ADR 0034): this page is the library of one workspace, /w/{slug}; its folders and trash are addressed from it.
  const LIBRARY = window.location.pathname.replace(/\/+$/, '');

  function problemText(xhr, fallback) {
    const problem = xhr && xhr.responseJSON;
    return problem && problem.title ? problem.title : fallback;
  }

  /** Shows a message on the next page, after a reload or navigation (sessionStorage, this tab only). */
  function toastAfterReload(message, undoEntryId) {
    try {
      window.sessionStorage.setItem(PENDING_TOAST, JSON.stringify({ message: message, undo: undoEntryId || null }));
    } catch (e) {
      // Private mode without storage: the change still happened; the page shows it.
    }
  }

  /** LIB-08: restores a trash entry with the trash page's form handler, then comes back here. */
  function restore(entryId) {
    const $form = $('<form method="post" class="d-none"></form>')
      .attr('action', LIBRARY + '/trash?id=' + encodeURIComponent(entryId) + '&handler=Restore&returnUrl=' + encodeURIComponent(window.location.pathname + window.location.search));
    $('<input type="hidden" name="__RequestVerificationToken">').val(window.nabu.antiforgeryToken()).appendTo($form);
    $form.appendTo(document.body).trigger('submit');
  }

  function showPendingToast() {
    let pending = null;
    try {
      pending = JSON.parse(window.sessionStorage.getItem(PENDING_TOAST) || 'null');
      window.sessionStorage.removeItem(PENDING_TOAST);
    } catch (e) {
      pending = null;
    }

    if (pending && pending.message) {
      window.nabu.toast(pending.message, pending.undo ? { actionText: t('Undo'), onAction: function () { restore(pending.undo); }, delay: 10000 } : {});
    }
  }

  $(function () {
    showPendingToast();
    const $tree = $('#folder-tree');
    const selected = String($tree.data('selected') || '');
    const canCreateAtTop = $('[data-folder-action="create"][data-parent-id=""]').length > 0;

    function attr(node, name) {
      return node && node.li_attr ? node.li_attr[name] : undefined;
    }

    function folderId(node) {
      return attr(node, 'data-folder-id');
    }

    if ($tree.length && $.fn.jstree) {
      $tree.jstree({
        core: {
          multiple: false,
          // A11Y-06: folders open and close at once for people who asked for less motion (jsTree slides them).
          animation: window.nabu.reducedMotion() ? false : 200,
          themes: { dots: false, responsive: false, stripes: false },
          check_callback: function (operation, node, parent) {
            if (operation !== 'move_node') {
              return false;
            }

            // A folder the person manages, into one they may add to (or the top level). Folders are listed by name,
            // so only the new parent matters, not the place among its folders.
            const target = parent.id === '#' ? canCreateAtTop : attr(parent, 'data-can-create') === 'true';
            return attr(node, 'data-can-manage') === 'true' && target;
          }
        },
        dnd: {
          copy: false,
          is_draggable: function (nodes) {
            return nodes.every(function (node) { return attr(node, 'data-can-manage') === 'true'; });
          }
        },
        plugins: ['dnd', 'wholerow']
      });

      // Opening a folder is following its link.
      $tree.on('select_node.jstree', function (event, data) {
        if (folderId(data.node) !== selected && data.node.a_attr && data.node.a_attr.href) {
          window.location.assign(data.node.a_attr.href);
        }
      });

      $tree.on('move_node.jstree', function (event, data) {
        if (data.parent === data.old_parent) {
          // Only the place among its siblings changed: folders are listed by name.
          window.location.reload();
          return;
        }

        const parentId = data.parent === '#' ? null : folderId($tree.jstree(true).get_node(data.parent));
        window.nabu.api('PUT', '/api/v1/folders/' + folderId(data.node) + '/parent', { parentId: parentId })
          .done(function () { toastAfterReload(t('Folder moved.')); })
          .fail(function (xhr) { toastAfterReload(problemText(xhr, t('The folder could not be moved.'))); })
          .always(function () { window.location.reload(); });
      });
    }

    // ------------------------------------------------------------ guides dragged onto a folder

    $(document).on('dragstart', '[data-guide-id][draggable="true"]', function (event) {
      event.originalEvent.dataTransfer.setData('application/x-nabu-guide', $(this).data('guide-id'));
      event.originalEvent.dataTransfer.effectAllowed = 'move';
    });

    // ADR 0074: pages are dragged onto folders as guides are.
    $(document).on('dragstart', '[data-page-id][draggable="true"]', function (event) {
      event.originalEvent.dataTransfer.setData('application/x-nabu-page', $(this).data('page-id'));
      event.originalEvent.dataTransfer.effectAllowed = 'move';
    });

    function dropTarget(event) {
      const $li = $(event.target).closest('#folder-tree li[data-can-create="true"]');
      const types = event.originalEvent.dataTransfer ? Array.prototype.slice.call(event.originalEvent.dataTransfer.types || []) : [];
      return $li.length && (types.indexOf('application/x-nabu-guide') >= 0 || types.indexOf('application/x-nabu-page') >= 0) ? $li : null;
    }

    $(document).on('dragover', '#folder-tree li', function (event) {
      const $li = dropTarget(event);
      if ($li) {
        event.preventDefault();
        event.stopPropagation();
        event.originalEvent.dataTransfer.dropEffect = 'move';
        $('#folder-tree .folder-drop-target').removeClass('folder-drop-target');
        $li.children('.jstree-anchor, a').first().addClass('folder-drop-target');
      }
    });

    $(document).on('dragleave drop', '#folder-tree', function () {
      $('#folder-tree .folder-drop-target').removeClass('folder-drop-target');
    });

    $(document).on('drop', '#folder-tree li', function (event) {
      const $li = dropTarget(event);
      if (!$li) {
        return;
      }

      event.preventDefault();
      event.stopPropagation();
      const guideId = event.originalEvent.dataTransfer.getData('application/x-nabu-guide');
      const pageId = event.originalEvent.dataTransfer.getData('application/x-nabu-page');
      const name = $.trim($li.children('.jstree-anchor, a').first().text());
      const url = pageId ? '/api/v1/pages/' + pageId + '/folder' : '/api/v1/guides/' + guideId + '/folder';
      window.nabu.api('PUT', url, { folderId: $li.data('folder-id') })
        .done(function () {
          window.nabu.toast(t('Moved to {0}.', name));
          if (window.nabu.library) {
            window.nabu.library.refresh();
          }
        })
        .fail(function (xhr) {
          window.nabu.toast(problemText(xhr, pageId ? t('The page could not be moved.') : t('The guide could not be moved.')), { variant: 'danger' });
        });
    });

    // ------------------------------------------------------------ folder commands

    const $actions = $('#folder-actions');
    const currentId = $actions.data('folder-id');
    const $nameDialog = $('#folder-name-dialog');
    const $nameForm = $('#folder-name-form');
    const $name = $('#folder-name');
    let nameMode = 'create';
    let createIn = null;

    function openNameDialog(mode, parentId, value) {
      nameMode = mode;
      createIn = parentId || null;
      const $title = $('#folder-name-title');
      const $submit = $nameForm.find('button[type="submit"]');
      $title.text($title.data(mode + '-title'));
      $submit.text($submit.data(mode + '-label'));
      $name.val(value || '').removeClass('is-invalid');
      bootstrap.Modal.getOrCreateInstance($nameDialog[0]).show();
    }

    $nameDialog.on('shown.bs.modal', function () { $name.trigger('focus').trigger('select'); });

    $nameForm.on('submit', function (event) {
      event.preventDefault();
      const name = $.trim($name.val());
      const request = nameMode === 'create'
        ? window.nabu.api('POST', '/api/v1/folders', { parentId: createIn, name: name })
        : window.nabu.api('PATCH', '/api/v1/folders/' + currentId, { name: name });
      request
        .done(function (created) {
          if (nameMode === 'create') {
            toastAfterReload(t('Folder created.'));
            window.location.assign(LIBRARY + '?folder=' + encodeURIComponent(created.id));
          } else {
            toastAfterReload(t('Folder renamed.'));
            window.location.reload();
          }
        })
        .fail(function (xhr) {
          $name.addClass('is-invalid');
          $('#folder-name-error').text(problemText(xhr, t('Something went wrong. Try again.')));
        });
    });

    $(document).on('click', '[data-folder-action]', function () {
      const $button = $(this);
      switch ($button.data('folder-action')) {
        case 'create':
          openNameDialog('create', $button.attr('data-parent-id'));
          break;
        case 'rename':
          openNameDialog('rename', null, $actions.data('folder-name'));
          break;
        case 'move':
          $('#folder-move-target').removeClass('is-invalid');
          bootstrap.Modal.getOrCreateInstance(document.getElementById('folder-move-dialog')).show();
          break;
        case 'restrict':
          window.nabu.confirm($button.data('question'), function () {
            window.nabu.api('PATCH', '/api/v1/folders/' + currentId, { restricted: $button.data('restricted') === true || $button.data('restricted') === 'true' })
              .done(function () { toastAfterReload(t('Who can see the folder has changed.')); window.location.reload(); })
              .fail(function (xhr) { window.nabu.toast(problemText(xhr, t('Something went wrong. Try again.')), { variant: 'danger' }); });
          });
          break;
        case 'approvals':
          // COL-04 (ADR 0058).
          const required = String($button.attr('data-required') || '0');
          const $select = $('#folder-approvals');
          if ($select.find('option[value="' + required + '"]').length === 0) {
            // Set through the API above what the list offers.
            $('<option></option>').val(required).text(t('{0} approvals', required)).appendTo($select);
          }

          $select.val(required).removeClass('is-invalid');
          bootstrap.Modal.getOrCreateInstance(document.getElementById('folder-approvals-dialog')).show();
          break;
        case 'delete':
          window.nabu.confirm($button.data('question'), function () {
            window.nabu.api('DELETE', '/api/v1/folders/' + currentId)
              .done(function (result) {
                const parent = $actions.data('parent-id');
                toastAfterReload(t('The folder was moved to the trash.'), result.trashEntryId);
                window.location.assign(parent ? LIBRARY + '?folder=' + encodeURIComponent(parent) : LIBRARY);
              })
              .fail(function (xhr) { window.nabu.toast(problemText(xhr, t('Something went wrong. Try again.')), { variant: 'danger' }); });
          });
          break;
      }
    });

    $('#folder-approvals-form').on('submit', function (event) {
      event.preventDefault();
      const required = Number($('#folder-approvals').val());
      window.nabu.api('PUT', '/api/v1/folders/' + currentId + '/approvals', { requiredApprovals: required })
        .done(function () {
          toastAfterReload(required === 0 ? t('The folder no longer requires approvals.') : t('The folder now requires approvals.'));
          window.location.reload();
        })
        .fail(function (xhr) {
          $('#folder-approvals').addClass('is-invalid');
          $('#folder-approvals-error').text(problemText(xhr, t('Something went wrong. Try again.')));
        });
    });

    $('#folder-move-form').on('submit', function (event) {
      event.preventDefault();
      const target = $('#folder-move-target').val();
      window.nabu.api('PUT', '/api/v1/folders/' + currentId + '/parent', { parentId: target || null })
        .done(function () { toastAfterReload(t('Folder moved.')); window.location.reload(); })
        .fail(function (xhr) {
          $('#folder-move-target').addClass('is-invalid');
          $('#folder-move-error').text(problemText(xhr, t('The folder could not be moved.')));
        });
    });
  });
})(jQuery);
