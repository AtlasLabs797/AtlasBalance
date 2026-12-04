// D-8: los colores del grafico eran texto libre: se podia guardar cualquier
// cosa y el grafico se rompia en silencio. Solo se acepta un color
// hexadecimal (#RGB o #RRGGBB) o el valor vacio, que significa "usa el color
// del tema".
export const COLOR_HEX_PATTERN = /^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6})$/;

interface ChartColorFieldProps {
  id: string;
  label: string;
  value: string;
  tokenLabel: string;
  tokenHex: string;
  listId: string;
  onChange: (next: string) => void;
}

// Campo de color del grafico: valida el hexadecimal, explica junto al campo
// cual es el formato esperado y muestra el color efectivo (el valor escrito o,
// si esta vacio, el del token del tema).
export function ChartColorField({ id, label, value, tokenLabel, tokenHex, listId, onChange }: ChartColorFieldProps) {
  const trimmed = value.trim();
  const invalid = trimmed.length > 0 && !COLOR_HEX_PATTERN.test(trimmed);
  const hintId = `${id}-hint`;
  const errorId = `${id}-error`;
  const previewHex = invalid || trimmed.length === 0 ? tokenHex : trimmed;

  return (
    <label className="config-field config-field--color">
      <span>{label}</span>
      <div className="config-color-control">
        <input
          id={id}
          list={listId}
          value={value}
          onChange={(event) => onChange(event.target.value)}
          aria-invalid={invalid}
          aria-describedby={invalid ? `${errorId} ${hintId}` : hintId}
          placeholder={tokenHex || '#1A2B3C'}
        />
        <span aria-hidden="true" className="config-color-dot" style={{ backgroundColor: previewHex || 'transparent' }} />
      </div>
      {invalid ? (
        <p className="auth-error" id={errorId} role="alert">
          El color no es válido. Escribe un hexadecimal como #1A2B3C (o #fff) y deja el campo vacío para usar el color del tema.
        </p>
      ) : null}
      <small id={hintId} className="import-muted">
        {`Vacío = color del tema (${tokenLabel}${tokenHex ? ` · ${tokenHex}` : ''}).`}
      </small>
    </label>
  );
}
