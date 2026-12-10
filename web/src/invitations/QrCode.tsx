import qrcode from 'qrcode-generator';
import { useMemo } from 'react';

/**
 * A QR code drawn as SVG paths. Not an <img src="data:...">: the CSP allows images from this
 * site only, and an innerHTML SVG string would need dangerouslySetInnerHTML.
 */
export function QrCode({ text, label }: { text: string; label: string }) {
  const { size, path } = useMemo(() => {
    const qr = qrcode(0, 'M');
    qr.addData(text);
    qr.make();
    const count = qr.getModuleCount();
    let d = '';
    for (let row = 0; row < count; row++) {
      for (let col = 0; col < count; col++) {
        if (qr.isDark(row, col)) {
          d += `M${String(col + 4)} ${String(row + 4)}h1v1h-1z`;
        }
      }
    }
    // A four-module quiet zone on every side, as the standard asks, so phones can find the code.
    return { size: count + 8, path: d };
  }, [text]);

  return (
    <svg role="img" aria-label={label} viewBox={`0 0 ${String(size)} ${String(size)}`} className="size-48 bg-white" shapeRendering="crispEdges">
      <path d={path} fill="#000" />
    </svg>
  );
}
