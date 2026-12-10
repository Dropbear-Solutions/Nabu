// IndexedDB for the recording store; everything else the background code needs is passed in by the tests.
import 'fake-indexeddb/auto';
import { beforeEach } from 'vitest';
import { useMessages } from '../src/shared/i18n';
import { getMessage } from './helpers';

// The extension's English messages, as the browser gives them (ADR 0049): what the tests read is what people read.
beforeEach(() => useMessages(getMessage));
