// USR-05 and USR-06: the "People and teams" part of the share dialogs of guides and folders
// (Pages/Shared/_AccessEditor.cshtml). Lists who has access to the item, adds people and teams with a level, changes
// levels and takes access away; every change is saved at once through /api/v1/{guides|folders}/{id}/access.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};
  const t = window.nabu.t;

  const roleNames = { Guest: t('Guest'), Viewer: t('Viewer'), Editor: t('Editor'), Admin: t('Admin'), Owner: t('Owner') };
  const levels = ['View', 'Comment', 'Edit', 'Manage'];
  const levelNames = { View: t('Can view'), Comment: t('Can comment'), Edit: t('Can edit'), Manage: t('Can manage') };

  function rank(level) {
    return levels.indexOf(level);
  }

  /** The path segment of a person or a team in the access API. */
  function segment(principalType) {
    return principalType === 'Team' ? 'teams' : 'users';
  }

  function detail(principal) {
    if (principal.principalType === 'Team') {
      return principal.members === 1 ? t('Team · 1 member') : t('Team · {0} members', window.nabu.formatNumber(principal.members || 0));
    }

    // SEC-08 (ADR 0037): a workspace API key, given access like a person; it has no email address.
    if (principal.isApiKey) {
      return principal.role ? t('API key · {0}', roleNames[principal.role] || principal.role) : t('API key · no longer a member');
    }

    return (principal.email ? principal.email + ' · ' : '') + (principal.role ? (roleNames[principal.role] || principal.role) : t('No longer an active member'));
  }

  function icon(principal) {
    return $('<i class="bi me-2 text-body-secondary" aria-hidden="true"></i>')
      .addClass(principal.principalType === 'Team' ? 'bi-people' : (principal.isApiKey ? 'bi-key' : 'bi-person'));
  }

  /**
   * Wires one access editor. options: prefix (of the element IDs), notify(text), showError(xhr), clearError().
   * Returns { open(base) }, which loads the item at base (its /access URL) and resets the form.
   */
  window.nabu.accessEditor = function (options) {
    const p = options.prefix;
    const $person = $('#' + p + '-person');
    const $suggestions = $('#' + p + '-suggestions');
    const $permission = $('#' + p + '-permission');
    const $addButton = $('#' + p + '-add-button');
    const $people = $('#' + p + '-people');
    const $inheritedGroup = $('#' + p + '-inherited-group');
    const $inherited = $('#' + p + '-inherited');
    let base = null;
    let chosen = null;
    let searchTimer = null;
    let searchSeq = 0;

    function levelSelect(entry) {
      const $select = $('<select class="form-select form-select-sm w-auto"></select>')
        .attr('aria-label', t('Access for {0}', entry.name));
      levels.forEach(function (level) {
        $('<option></option>').attr('value', level).text(levelNames[level])
          .prop('disabled', rank(level) > rank(entry.maxLevel)).appendTo($select);
      });
      $select.val(entry.level);
      $select.on('change', function () {
        options.clearError();
        const previous = entry.level;
        $select.prop('disabled', true);
        window.nabu.api('PUT', base + '/' + segment(entry.principalType) + '/' + entry.principalId, { level: $select.val() })
          .done(function (saved) {
            entry.level = saved.level;
            options.notify(t('{0}: {1}.', entry.name, levelNames[saved.level]));
          })
          .fail(function (xhr) {
            $select.val(previous);
            options.showError(xhr);
          })
          .always(function () { $select.prop('disabled', false); });
      });
      return $select;
    }

    function entryRow(entry) {
      const $row = $('<li class="list-group-item d-flex flex-wrap align-items-center gap-2"></li>')
        .addClass(entry.principalType === 'Team' ? 'share-team' : 'share-person')
        .attr('data-principal', entry.principalType + ':' + entry.principalId);
      const $who = $('<div class="flex-grow-1 min-w-0"></div>').appendTo($row);
      $('<div class="fw-medium text-truncate"></div>').append(icon(entry)).append(document.createTextNode(entry.name)).appendTo($who);
      $('<div class="small text-body-secondary text-truncate"></div>').text(detail(entry)).appendTo($who);
      if (entry.maxLevel === 'None') {
        $('<span class="badge bg-body-tertiary text-body border"></span>').text(levelNames[entry.level] || entry.level).appendTo($row);
      } else {
        levelSelect(entry).appendTo($row);
      }

      $('<button type="button" class="btn btn-sm btn-outline-danger"></button>')
        .append('<i class="bi bi-x-lg" aria-hidden="true"></i>')
        .append($('<span class="visually-hidden"></span>').text(t('Remove access for {0}', entry.name)))
        .attr('title', t('Remove'))
        .on('click', function () {
          options.clearError();
          const $button = $(this).prop('disabled', true);
          window.nabu.api('DELETE', base + '/' + segment(entry.principalType) + '/' + entry.principalId)
            .done(function () {
              $row.remove();
              options.notify(t('{0} no longer has access here.', entry.name));
            })
            .fail(function (xhr) {
              $button.prop('disabled', false);
              options.showError(xhr);
            });
        })
        .appendTo($row);
      return $row;
    }

    function ownerRow(owner) {
      const $row = $('<li class="list-group-item d-flex align-items-center gap-2"></li>');
      $('<div class="flex-grow-1 fw-medium text-truncate"></div>').append(icon({ principalType: 'User' })).append(document.createTextNode(owner.displayName)).appendTo($row);
      $('<span class="badge bg-body-tertiary text-body border"></span>').text(t('Owner')).appendTo($row);
      return $row;
    }

    function inheritedRow(entry) {
      const $row = $('<li class="list-group-item d-flex flex-wrap align-items-center gap-2 px-0 share-inherited"></li>');
      const $who = $('<div class="flex-grow-1 min-w-0"></div>').appendTo($row);
      $('<div class="text-truncate"></div>').append(icon(entry)).append(document.createTextNode(entry.name)).appendTo($who);
      $('<div class="small text-body-secondary text-truncate"></div>')
        .text(entry.folderName ? t('From the folder “{0}”', entry.folderName) : t('From a folder above'))
        .appendTo($who);
      $('<span class="small text-body-secondary"></span>').text(levelNames[entry.level] || entry.level).appendTo($row);
      return $row;
    }

    function load() {
      return window.nabu.api('GET', base).done(function (data) {
        $people.empty();
        if (data.owner) {
          // COL-05: guide-owner.js adds "Transfer ownership" to the owner's row.
          const $owner = ownerRow(data.owner).addClass('share-owner');
          $people.append($owner).trigger('nabu:owner-shown', [$owner, data.owner]);
        }

        data.entries.forEach(function (entry) { $people.append(entryRow(entry)); });
        $inherited.empty();
        data.inherited.forEach(function (entry) { $inherited.append(inheritedRow(entry)); });
        $inheritedGroup.prop('hidden', data.inherited.length === 0);
        if (!data.owner && data.entries.length === 0) {
          $('<li class="list-group-item small text-body-secondary share-nobody"></li>').text(t('No one has been given access here yet.')).appendTo($people);
        }
      });
    }

    function limit(maxLevel) {
      $permission.find('option').each(function () {
        $(this).prop('disabled', rank(this.value) > rank(maxLevel));
      });
      if (rank($permission.val()) > rank(maxLevel)) {
        $permission.val(maxLevel);
      }
    }

    function choose(candidate) {
      chosen = candidate;
      $person.val(candidate.principalType === 'Team' ? candidate.name : candidate.name + (candidate.email ? ' <' + candidate.email + '>' : ''));
      limit(candidate.maxLevel);
      $addButton.prop('disabled', false);
      hideSuggestions();
    }

    function hideSuggestions() {
      $suggestions.prop('hidden', true).empty();
      $person.attr('aria-expanded', 'false').removeAttr('aria-activedescendant');
    }

    /** Shows the suggestions; the one highlighted with the arrow keys stays highlighted if newer results still have it. */
    function showSuggestions(candidates) {
      const $active = $suggestions.find('.share-suggestion.active');
      const activeKey = $active.length ? $active.data('candidate').principalType + ':' + $active.data('candidate').principalId : null;
      $suggestions.empty();
      $person.removeAttr('aria-activedescendant');
      if (candidates.length === 0) {
        $('<div class="list-group-item small text-body-secondary"></div>').text(t('No one else in this workspace matches.')).appendTo($suggestions);
      }

      candidates.forEach(function (candidate, index) {
        const $item = $('<button type="button" class="list-group-item list-group-item-action share-suggestion" role="option" tabindex="-1"></button>')
          .attr('id', p + '-suggestion-' + index)
          .on('mousedown', function (e) { e.preventDefault(); })
          .on('click', function () { choose(candidate); $person.trigger('focus'); });
        $('<div class="fw-medium"></div>').append(icon(candidate)).append(document.createTextNode(candidate.name)).appendTo($item);
        $('<div class="small text-body-secondary"></div>').text(detail(candidate)).appendTo($item);
        $item.data('candidate', candidate).appendTo($suggestions);
        if (candidate.principalType + ':' + candidate.principalId === activeKey) {
          $item.addClass('active').attr('aria-selected', 'true');
          $person.attr('aria-activedescendant', $item.attr('id'));
        }
      });
      $suggestions.prop('hidden', false);
      $person.attr('aria-expanded', 'true');
    }

    function search() {
      const seq = ++searchSeq;
      window.nabu.api('GET', base + '/candidates?q=' + encodeURIComponent($person.val().trim()))
        .done(function (candidates) {
          if (seq === searchSeq && document.activeElement === $person[0]) {
            showSuggestions(candidates);
          }
        })
        .fail(options.showError);
    }

    function moveActive(step) {
      const $items = $suggestions.find('.share-suggestion');
      if ($items.length === 0) {
        return;
      }

      let index = $items.index($items.filter('.active'));
      index = index < 0 ? (step > 0 ? 0 : $items.length - 1) : (index + step + $items.length) % $items.length;
      $items.removeClass('active').attr('aria-selected', 'false');
      const $active = $items.eq(index).addClass('active').attr('aria-selected', 'true');
      $person.attr('aria-activedescendant', $active.attr('id'));
      $active[0].scrollIntoView({ block: 'nearest' });
    }

    function reset() {
      chosen = null;
      $person.val('');
      $permission.val('View').find('option').prop('disabled', false);
      $addButton.prop('disabled', true);
      hideSuggestions();
    }

    $person.on('input', function () {
      chosen = null;
      $addButton.prop('disabled', true);
      $permission.find('option').prop('disabled', false);
      clearTimeout(searchTimer);
      searchTimer = setTimeout(search, 200);
    }).on('focus', function () {
      if (!chosen && base) {
        search();
      }
    }).on('blur', function () {
      setTimeout(hideSuggestions, 150);
    }).on('keydown', function (e) {
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        e.preventDefault();
        if ($suggestions.prop('hidden')) {
          search();
        } else {
          moveActive(e.key === 'ArrowDown' ? 1 : -1);
        }
      } else if (e.key === 'Enter' && !$suggestions.prop('hidden')) {
        const $active = $suggestions.find('.share-suggestion.active');
        if ($active.length) {
          e.preventDefault();
          choose($active.data('candidate'));
        }
      } else if (e.key === 'Escape' && !$suggestions.prop('hidden')) {
        e.preventDefault();
        e.stopPropagation();
        hideSuggestions();
      }
    });

    $('#' + p + '-add').on('submit', function (e) {
      e.preventDefault();
      if (!chosen) {
        return;
      }

      options.clearError();
      const candidate = chosen;
      $addButton.prop('disabled', true);
      window.nabu.api('PUT', base + '/' + segment(candidate.principalType) + '/' + candidate.principalId, { level: $permission.val() })
        .done(function (entry) {
          $people.find('.share-nobody').remove();
          $people.find('[data-principal="' + entry.principalType + ':' + entry.principalId + '"]').remove();
          $people.append(entryRow(entry));
          reset();
          options.notify(t('Shared with {0}.', entry.name));
        })
        .fail(function (xhr) {
          $addButton.prop('disabled', false);
          options.showError(xhr);
        });
    });

    return {
      open: function (url) {
        base = url;
        reset();
        return load();
      },
    };
  };
})(jQuery);
