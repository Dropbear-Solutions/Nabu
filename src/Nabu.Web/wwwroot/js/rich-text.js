// EDT-01 and PAG-01: the rich-text boxes of the guide and page editors (Quill). They offer the formats the server keeps
// (SEC-14: it sanitises whatever arrives), and their toolbar buttons are named in the page's language.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};
  const t = window.nabu.t;

  /** L10N-01 and A11Y-03: Quill names its buttons after formats ("bold", "list: ordered"); these are the page's words. */
  const toolbarLabels = {
    'ql-bold': t('Bold'),
    'ql-italic': t('Italic'),
    'ql-underline': t('Underline'),
    'ql-strike': t('Strikethrough'),
    'ql-link': t('Link'),
    'ql-code': t('Code'),
    'ql-blockquote': t('Quote'),
    'ql-code-block': t('Code block'),
    'ql-clean': t('Clear formatting')
  };

  function labelToolbar(quill) {
    $(quill.getModule('toolbar').container).find('button').each(function () {
      const $button = $(this);
      const label = $button.hasClass('ql-list')
        ? ($button.val() === 'ordered' ? t('Numbered list') : t('Bulleted list'))
        : Object.keys(toolbarLabels).filter(function (name) { return $button.hasClass(name); }).map(function (name) { return toolbarLabels[name]; })[0];
      if (label) {
        $button.attr({ 'aria-label': label, title: label });
      }
    });
  }

  // L10N-01: the words Quill's link tooltip and the callouts (EDT-07) show come from CSS (site.css reads these).
  [
    ['--nabu-ql-visit', t('Visit URL:')],
    ['--nabu-ql-enter-link', t('Enter link:')],
    ['--nabu-ql-edit', t('Edit')],
    ['--nabu-ql-save', t('Save')],
    ['--nabu-ql-remove', t('Remove')],
    ['--nabu-ql-callout', t('Callout')],
    ['--nabu-ql-callout-tip', t('Tip')],
    ['--nabu-ql-callout-note', t('Note')],
    ['--nabu-ql-callout-warning', t('Warning')],
    ['--nabu-ql-callout-danger', t('Danger')]
  ].forEach(function (pair) {
    document.documentElement.style.setProperty(pair[0], JSON.stringify(pair[1]));
  });

  // EDT-07: a callout inside a step's text. Each line of it is a <div class="nabu-callout" data-callout="tip">; the
  // server joins neighbouring lines of one style into one callout of paragraphs, which this blot reads back.
  const calloutStyles = ['tip', 'note', 'warning', 'danger'];
  const calloutLabels = { tip: t('Tip'), note: t('Note'), warning: t('Warning'), danger: t('Danger') };
  const Block = Quill.import('blots/block');

  class CalloutBlot extends Block {
    static create(value) {
      const node = super.create(value);
      node.setAttribute('data-callout', calloutStyles.indexOf(value) >= 0 ? value : 'note');
      return node;
    }

    static formats(node) {
      if (!node.classList || !node.classList.contains('nabu-callout')) {
        return undefined;
      }

      const style = node.getAttribute('data-callout');
      return calloutStyles.indexOf(style) >= 0 ? style : 'note';
    }
  }

  CalloutBlot.blotName = 'callout';
  CalloutBlot.tagName = 'DIV';
  CalloutBlot.className = 'nabu-callout';
  Quill.register(CalloutBlot, true);

  /** A11Y-03: the callout picker says what it does and which style the line has, in the page's language. */
  function labelCallouts(quill) {
    const $picker = $(quill.getModule('toolbar').container).find('.ql-picker.ql-callout');
    if (!$picker.length) {
      return;
    }

    $picker.find('.ql-picker-item').each(function () {
      const style = $(this).attr('data-value');
      const label = style ? calloutLabels[style] : t('No callout');
      $(this).attr({ 'data-label': label, 'aria-label': label, title: label });
    });
    const $label = $picker.find('.ql-picker-label');
    $label.attr({ title: t('Callout') });
    function name() {
      const style = $label.attr('data-value');
      $label.attr('aria-label', style ? t('Callout: {0}', calloutLabels[style]) : t('Callout'));
    }

    name();
    quill.on('editor-change', name);
  }

  window.nabu.richText = {
    /**
     * A rich-text box in `element`; `onChange` runs after every change the person makes (not after setHtml).
     * `options.callouts` (EDT-07) adds the callout picker: a step's text can hold tips, notes, warnings and dangers.
     */
    create: function (element, placeholder, onChange, options) {
      const callouts = !!(options && options.callouts);
      const formats = ['bold', 'italic', 'underline', 'strike', 'link', 'code', 'list', 'blockquote', 'code-block'];
      const toolbar = [['bold', 'italic', 'underline', 'strike'], ['link', 'code'], [{ list: 'ordered' }, { list: 'bullet' }], ['blockquote', 'code-block']];
      // Tab leaves the editor instead of typing a tab, so the page stays usable from the keyboard.
      const bindings = { tab: { key: 'Tab', handler: function () { return true; } } };
      if (callouts) {
        formats.push('callout');
        toolbar.push([{ callout: [false].concat(calloutStyles) }]);
        // Enter on an empty line of a callout ends the callout, as it ends a list.
        bindings.calloutExit = {
          key: 'Enter',
          collapsed: true,
          format: ['callout'],
          empty: true,
          handler: function (range) {
            this.quill.formatLine(range.index, range.length, { callout: false }, 'user');
          }
        };
      }

      toolbar.push(['clean']);
      const quill = new Quill(element, {
        theme: 'snow',
        placeholder: placeholder,
        formats: formats,
        modules: { toolbar: toolbar, keyboard: { bindings: bindings } }
      });
      labelToolbar(quill);
      labelCallouts(quill);
      quill.on('text-change', function (delta, old, source) {
        if (source === 'user') {
          onChange();
        }
      });
      return quill;
    },

    /** The box's HTML. Quill writes every space as &nbsp;; plain spaces keep search and exports clean. */
    html: function (quill) {
      return quill.getSemanticHTML().replace(/&nbsp;/g, ' ');
    },

    /**
     * Replaces what the box holds, without counting it as a change the person made. EDT-13: nor as one Ctrl+Z in the
     * box undoes, which would empty it: Quill's history records every change, its own silent ones included.
     */
    setHtml: function (quill, html) {
      quill.setContents(quill.clipboard.convert({ html: html || '' }), 'silent');
      quill.history.clear();
    }
  };
})(jQuery);
