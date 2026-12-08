/**
 * Which pages Nabu may record, follow and take screenshots of. Every decision goes through {@link isRecordable}: the
 * recorder is injected into a tab or a frame (CAP-14), a tab is followed (CAP-06, CAP-11) and a screenshot is taken
 * (CAP-02) only when it says yes, with the recording's site rules (CAP-16, ADR 0046): any web page (http or https) that
 * no source blocks and every list of allowed sites allows; never the browser's own pages, the extension's pages or
 * other extensions'. The rules live in shared/sites.ts, which the options page uses too.
 */
export { isRecordable, isWebPage, NO_SITE_RULES, type SiteRules } from '../shared/sites';
