// Windows and Android: AES-256-GCM, the one AEAD that Windows 10 and Java both carry.
import { gcm } from '@noble/ciphers/aes.js';
import { protectForm } from './seal-common.js';

protectForm(gcm);
