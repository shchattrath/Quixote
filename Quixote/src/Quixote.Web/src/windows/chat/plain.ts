/** A message as one plain line or bubble, without its Markdown marks. */
export const plain = (text: string) =>
  text
    .replace(/^\s*(```.*|#{1,6}\s+|>\s+|[-*+]\s+)/gm, "")
    .replace(/!?\[([^\]]*)\]\([^)]*\)/g, "$1")
    .replace(/(\*\*|__|~~|`)(.+?)\1/g, "$2")
    .replace(/(^|\W)\*([^*\n]+)\*(?=\W|$)/g, "$1$2");
