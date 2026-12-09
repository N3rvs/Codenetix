export function BrandMark({ size = 28 }: { size?: number }) {
  return (
    <svg
      className="brand-mark-svg"
      width={size}
      height={size}
      viewBox="0 0 32 32"
      fill="none"
      aria-hidden="true"
      focusable="false"
    >
      <rect className="brand-mark-bg" x="1.5" y="1.5" width="29" height="29" rx="8" />
      <path
        className="brand-mark-c"
        d="M21.8 10.6A7.6 7.6 0 0 0 9 16a7.6 7.6 0 0 0 12.8 5.4"
        strokeWidth="2.6"
        strokeLinecap="round"
      />
      <path
        className="brand-mark-branch"
        d="M14.5 11.5v9M14.5 17.5c0-2.1 2.2-2.8 4.5-2.8"
        strokeWidth="2"
        strokeLinecap="round"
      />
      <circle className="brand-mark-node" cx="14.5" cy="11.5" r="1.8" />
      <circle className="brand-mark-node" cx="19.5" cy="14.7" r="2" />
    </svg>
  )
}
