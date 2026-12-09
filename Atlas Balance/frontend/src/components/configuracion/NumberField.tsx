import { useEffect, useState } from 'react';
import { parseOptionalNumberInput } from '@/utils/numberInput';

interface NumberFieldProps {
  fieldKey: string;
  value: number;
  min?: number;
  max?: number;
  step?: number;
  onValue: (next: number) => void;
}

// F-8: campo numerico con texto local. Se puede vaciar (el campo queda vacio,
// no 0) y un valor vacio no se convierte en 0 al guardar: si el campo esta
// vacio se conserva el ultimo valor valido de la configuracion.
export function NumberField({ fieldKey, value, min, max, step, onValue }: NumberFieldProps) {
  const [text, setText] = useState(() => String(value));

  useEffect(() => {
    // Sincroniza cuando el valor externo cambia (carga/guardado) y el texto
    // local ya no representa ese valor. Un campo vacio se deja como esta.
    setText((prev) => (parseOptionalNumberInput(prev) === value ? prev : String(value)));
  }, [value]);

  return (
    <input
      id={fieldKey}
      type="number"
      min={min}
      max={max}
      step={step}
      value={text}
      onChange={(e) => {
        const raw = e.target.value;
        setText(raw);
        const parsed = parseOptionalNumberInput(raw);
        if (parsed !== null) {
          onValue(parsed);
        }
      }}
    />
  );
}
