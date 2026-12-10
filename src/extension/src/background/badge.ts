import { t } from '../shared/i18n';
import type { LocalRecording } from './db';

/** Text and colour of the toolbar badge. */
export type Badge = [text: string, colour: string];

const NONE: Badge = ['', '#000000'];

/**
 * The toolbar badge for the recordings on this computer: the one being made first (… counting down, REC, II), else
 * an upload running (UP, … while the guide is made), else one that needs the person (!), else how many wait (CAP-09).
 * REC and UP are words, so they are the extension's messages (L10N-01); the rest are signs.
 */
export function badgeFor(recordings: LocalRecording[], uploadingId?: string): Badge {
  const making = recordings.find((r) => r.phase === 'countdown' || r.phase === 'recording' || r.phase === 'paused');
  switch (making?.phase) {
    case 'countdown':
      return ['…', '#6c757d'];
    case 'recording':
      return [t('badgeRecording'), '#dc3545'];
    case 'paused':
      return ['II', '#6c757d'];
  }

  const running = recordings.find((r) => r.id === uploadingId);
  if (running?.phase === 'uploading') {
    return [t('badgeUploading'), '#0d6efd'];
  }

  if (running?.phase === 'generating') {
    return ['…', '#0d6efd'];
  }

  if (recordings.some((r) => r.phase === 'failed')) {
    return ['!', '#fd7e14'];
  }

  const waiting = recordings.filter((r) => r.phase === 'queued' || r.phase === 'uploading' || r.phase === 'generating').length;
  return waiting > 0 ? [String(waiting), '#6c757d'] : NONE;
}
