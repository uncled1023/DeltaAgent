// Things to show Delta, read the way the phone app sends them (Platforms/Android/Attachments.cs): pictures scaled to at
// most 1568 px on the long side (what the model reads at full detail), turned upright and sent as JPEG; PDFs as they
// are (20 MB at most); text files as text (the first 200,000 characters). The shape is the server's AskAttachment.

const MAX_IMAGE_SIDE = 1568;
const MAX_PDF_BYTES = 20_000_000;
const MAX_TEXT_CHARS = 200_000;
/** Base64 for one message: Delta's server takes requests up to 30 MB. */
export const MAX_TOTAL_DATA = 28_000_000;
export const MAX_ATTACHMENTS = 6;

/** For a file input: what Delta can read. */
export const ACCEPT = 'image/*,application/pdf,text/*,.txt,.md,.csv,.tsv,.json,.xml,.log,.ics,.vcf,.yaml,.yml,.html,.htm';

const TEXT_TYPES = /^(text\/|application\/(json|xml|x-yaml|yaml|csv|ld\+json)$)/;
const TEXT_NAMES = /\.(txt|md|markdown|csv|tsv|json|xml|log|ics|vcf|yaml|yml|html?|ini|conf|cfg|srt|vtt)$/i;

/** A picked, pasted or dropped file → { kind, mediaType, data, text, name }. Throws with a message to show if it can't. */
export async function readAttachment(file, name = file.name || 'picture') {
  const type = file.type ?? '';
  if (type.startsWith('image/')) {
    return { kind: 'image', mediaType: 'image/jpeg', data: await shrink(file), text: null, name };
  }
  if (type === 'application/pdf' || /\.pdf$/i.test(file.name ?? '')) {
    if (file.size > MAX_PDF_BYTES) throw new Error(`${name} is too big to send (20 MB at most).`);
    return { kind: 'pdf', mediaType: 'application/pdf', data: await base64(file), text: null, name };
  }
  if (TEXT_TYPES.test(type) || TEXT_NAMES.test(file.name ?? '')) {
    const text = await file.slice(0, MAX_TEXT_CHARS * 4).text();
    return { kind: 'text', mediaType: 'text/plain', data: null, text: text.slice(0, MAX_TEXT_CHARS), name };
  }
  throw new Error(`Delta can read pictures, PDFs and text files, not ${name}.`);
}

/** A photo as base64 JPEG, upright, at most 1568 px on the long side. */
export async function shrink(file) {
  let bitmap;
  try {
    bitmap = await createImageBitmap(file, { imageOrientation: 'from-image' });
  } catch {
    throw new Error(`Couldn't open ${file.name || 'that picture'}: this browser can't read that kind of picture.`);
  }
  const scale = Math.min(1, MAX_IMAGE_SIDE / Math.max(bitmap.width, bitmap.height));
  const canvas = Object.assign(document.createElement('canvas'), { width: Math.round(bitmap.width * scale), height: Math.round(bitmap.height * scale) });
  const g = canvas.getContext('2d');
  g.fillStyle = '#fff';  // a transparent PNG gets white behind it, not JPEG's black
  g.fillRect(0, 0, canvas.width, canvas.height);
  g.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
  bitmap.close?.();
  return canvas.toDataURL('image/jpeg', 0.85).split(',')[1];
}

function base64(file) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).split(',')[1] ?? '');
    reader.onerror = () => reject(new Error(`Couldn't read ${file.name}.`));
    reader.readAsDataURL(file);
  });
}
