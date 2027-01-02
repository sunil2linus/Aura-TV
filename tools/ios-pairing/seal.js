// iOS: CryptoKit's combined ChaChaPoly format.
import { chacha20poly1305 } from '@noble/ciphers/chacha.js';
import { protectForm } from './seal-common.js';

protectForm(chacha20poly1305);
