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

  // L10N-01: the words Quill's link tooltip shows come from CSS (site.css reads these properties).
  [
    ['--nabu-ql-visit', t('Visit URL:')],
    ['--nabu-ql-enter-link', t('Enter link:')],
    ['--nabu-ql-edit', t('Edit')],
    ['--nabu-ql-save', t('Save')],
    ['--nabu-ql-remove', t('Remove')]
  ].forEach(function (pair) {
    document.documentElement.style.setProperty(pair[0], JSON.stringify(pair[1]));
  });

  window.nabu.richText = {
    /** A rich-text box in `element`; `onChange` runs after every change the person makes (not after setHtml). */
    create: function (element, placeholder, onChange) {
      const quill = new Quill(element, {
        theme: 'snow',
        placeholder: placeholder,
        formats: ['bold', 'italic', 'underline', 'strike', 'link', 'code', 'list', 'blockquote', 'code-block'],
        modules: {
          toolbar: [['bold', 'italic', 'underline', 'strike'], ['link', 'code'], [{ list: 'ordered' }, { list: 'bullet' }], ['blockquote', 'code-block'], ['clean']],
          keyboard: {
            // Tab leaves the editor instead of typing a tab, so the page stays usable from the keyboard.
            bindings: { tab: { key: 'Tab', handler: function () { return true; } } }
          }
        }
      });
      labelToolbar(quill);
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

    /** Replaces what the box holds, without counting it as a change the person made. */
    setHtml: function (quill, html) {
      quill.setContents(quill.clipboard.convert({ html: html || '' }), 'silent');
    }
  };
})(jQuery);
