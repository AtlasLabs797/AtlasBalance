import { useEffect, useState } from 'react';
import { parseStrictDecimal } from '@/utils/formatters';

// Importe decimal no negativo: vacio = 0; invalido/negativo = null.
function parseDecimalInput(raw: string): number | null {
  if (!raw.trim()) {
    return 0;
  }
  const parsed = parseStrictDecimal(raw);
  return parsed === null || parsed < 0 ? null : parsed;
}

// toFixed evita la notacion cientifica (1e-7); se recortan ceros sobrantes.
function decimalToInput(value: number): string {
  if (!Number.isFinite(value)) {
    return '';
  }
  return value.toFixed(8).replace(/\.?0+$/, '').replace('.', ',');
}

interface DecimalFieldProps {
  fieldKey: string;
  value: number;
  onValue: (next: number) => void;
  onValidity: (fieldKey: string, valid: boolean) => void;
}

// Campo de importe con texto local (admite coma europea) que propaga el numero
// ya parseado al estado de configuracion; si el texto no es valido avisa por
// onValidity para bloquear el guardado.
export function DecimalField({ fieldKey, value, onValue, onValidity }: DecimalFieldProps) {
  const [text, setText] = useState(() => decimalToInput(value));

  useEffect(() => {
    // Sincroniza cuando el valor externo cambia (carga/guardado) y ya no coincide con el texto
    if (parseDecimalInput(text) !== value) {
      setText(decimalToInput(value));
      onValidity(fieldKey, true);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps -- solo reacciona al valor externo
  }, [value]);

  useEffect(() => () => onValidity(fieldKey, true), [fieldKey, onValidity]);

  return (
    <input
      type="text"
      inputMode="decimal"
      autoComplete="off"
      value={text}
      aria-invalid={parseDecimalInput(text) === null}
      onChange={(e) => {
        const raw = e.target.value;
        setText(raw);
        const parsed = parseDecimalInput(raw);
        onValidity(fieldKey, parsed !== null);
        if (parsed !== null) {
          onValue(parsed);
        }
      }}
    />
  );
}
