// LIB-04: the tags of a guide (or, ADR 0074, a page) in its editor. Type a name and press Enter, or pick a suggestion, to add a tag; the
// button on a tag takes it off. Each change saves the whole list; the suggestions are the workspace's tags.
(function ($) {
  'use strict';

  const t = window.nabu.t;

  $(function () {
    const $box = $('#guide-tags');
    if (!$box.length) {
      return;
    }

    // ADR 0074: a page's tag box names its own address.
    const url = $box.data('url') || ('/api/v1/guides/' + $box.data('guide-id') + '/tags');
    const $list = $('#guide-tag-list');
    const $input = $('#guide-tag-input');
    const $options = $('#guide-tag-options');
    let tags = $box.data('tags') || [];
    let suggestionsLoaded = false;
    let saving = $.Deferred().resolve().promise();

    function render() {
      $list.empty();
      tags.forEach(function (tag) {
        const $item = $('<li class="badge rounded-pill d-inline-flex align-items-center gap-1 tag-chip"></li>').addClass('tag-colour-' + (tag.colour || 'grey'));
        $('<span></span>').text(tag.name).appendTo($item);
        $('<button type="button" class="btn-close"></button>')
          .attr('aria-label', t('Remove the tag {0}', tag.name))
          .on('click', function () {
            save(tags.filter(function (other) { return other !== tag; }).map(function (other) { return other.name; }));
            $input.trigger('focus');
          })
          .appendTo($item);
        $item.appendTo($list);
      });
    }

    function loadSuggestions() {
      if (suggestionsLoaded) {
        return;
      }

      suggestionsLoaded = true;
      window.nabu.api('GET', '/api/v1/tags').done(function (all) {
        $options.empty();
        all.forEach(function (tag) {
          $('<option></option>').attr('value', tag.name).appendTo($options);
        });
      });
    }

    /** Saves exactly these names, one save after another. */
    function save(names) {
      saving = saving.then(function () {
        return window.nabu.api('PUT', url, { tags: names }).then(function (saved) {
          tags = saved;
          render();
          suggestionsLoaded = false;
        }, function (xhr) {
          const problem = xhr.responseJSON;
          window.nabu.toast(problem && problem.title ? problem.title : t('The tags could not be saved. Try again.'), { variant: 'danger' });
          return $.Deferred().resolve().promise();
        });
      });
      return saving;
    }

    function add() {
      const name = $.trim($input.val()).replace(/\s+/g, ' ');
      if (!name) {
        return;
      }

      $input.val('');
      if (tags.some(function (tag) { return tag.name.toLocaleUpperCase() === name.toLocaleUpperCase(); })) {
        return;
      }

      save(tags.map(function (tag) { return tag.name; }).concat([name]));
    }

    $input.on('focus', loadSuggestions);
    $input.on('keydown', function (event) {
      if (event.key === 'Enter' || event.key === ',') {
        event.preventDefault();
        add();
      }
    });

    // Picking a suggestion from the list fires "change" without a key press.
    $input.on('change', function () {
      if ($options.find('option').filter(function () { return this.value === $input.val(); }).length) {
        add();
      }
    });

    render();
  });
})(jQuery);
