const MAX_VERSION_COMPONENT = 2_147_483_647;
const STABLE_VERSION_PATTERN = /^(?:v)?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/u;
const PREVIEW_VERSION_PATTERN = /^(?:v)?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)-preview\.([1-9]\d*)$/u;

/** 正式发布工具只接收规范稳定版和 preview 序号，逐段检查范围，避免按字典序比较。 */
export function parseReleaseVersion(value) {
  if (typeof value !== 'string') return null;
  const normalized = value.trim();
  let match = STABLE_VERSION_PATTERN.exec(normalized);
  if (match) {
    const numericParts = match.slice(1, 4).map(Number);
    if (numericParts.some((part) => !Number.isSafeInteger(part) || part > MAX_VERSION_COMPONENT)) return null;
    return {
      version: `${match[1]}.${match[2]}.${match[3]}`,
      channel: 'stable',
      major: numericParts[0],
      minor: numericParts[1],
      patch: numericParts[2],
      preview: null,
    };
  }

  match = PREVIEW_VERSION_PATTERN.exec(normalized);
  if (!match) return null;
  const numericParts = match.slice(1, 5).map(Number);
  if (numericParts.some((part) => !Number.isSafeInteger(part))
    || numericParts.slice(0, 3).some((part) => part > MAX_VERSION_COMPONENT)) return null;
  return {
    version: `${match[1]}.${match[2]}.${match[3]}-preview.${match[4]}`,
    channel: 'preview',
    major: numericParts[0],
    minor: numericParts[1],
    patch: numericParts[2],
    preview: numericParts[3],
  };
}

/** 同一主次修订号下，正式版排在所有已有预览版之后。 */
export function compareReleaseVersions(left, right) {
  for (const key of ['major', 'minor', 'patch']) {
    if (left[key] !== right[key]) return left[key] - right[key];
  }
  if (left.preview === null && right.preview === null) return 0;
  if (left.preview === null) return 1;
  if (right.preview === null) return -1;
  return left.preview - right.preview;
}
