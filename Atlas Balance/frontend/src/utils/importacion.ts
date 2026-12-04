// Helpers puros de ImportacionPage (sin React ni estado): se extraen del
// componente para poder reutilizarlos y testearlos sin montar la pagina.

import { AxiosError } from 'axios';
import { extractErrorMessage } from '@/utils/errorMessage';
import type { ImportValidationResult } from '@/types';

// H4 (Fase 3 del plan de duplicados): etiqueta de la fila que ya esta en la
// cuenta y no se volvera a guardar.
export const ETIQUETA_YA_IMPORTADA = 'Ya importada';

type ImportValidationRow = ImportValidationResult['filas'][number];

export function getApiErrorMessage(error: unknown, fallback: string): string {
  if (error instanceof AxiosError) {
    return extractErrorMessage(error, fallback);
  }

  return extractErrorMessage(error, fallback);
}

export function getValidationStatusLabel(row: ImportValidationRow, indicesDuplicados: number[] = []): string {
  if (!row.valida) {
    return 'Error bloqueante';
  }

  if (indicesDuplicados.includes(row.indice)) {
    return ETIQUETA_YA_IMPORTADA;
  }

  if (row.advertencias.length > 0) {
    return 'Aviso importable';
  }

  return 'Válida';
}

// H4 (Fase 3 del plan de duplicados): las filas que ya estan en la cuenta se
// apagan con la clase "duplicada" (el backend las omite al importar).
export function getValidationRowClassName(row: ImportValidationRow, indicesDuplicados: number[] = []): string {
  if (!row.valida) {
    return 'invalid';
  }

  if (indicesDuplicados.includes(row.indice)) {
    return 'duplicada';
  }

  if (row.advertencias.length > 0) {
    return 'warning';
  }

  return '';
}

// Las filas "Ya importada" pueden seguir marcadas, pero el backend las omite:
// no cuentan como filas que se van a importar.
export function contarFilasAImportar(selectedRows: number[], indicesDuplicados: number[] = []): number {
  const duplicadas = new Set(indicesDuplicados);
  return selectedRows.filter((indice) => !duplicadas.has(indice)).length;
}

export function detectSeparator(lines: string[]): 'tab' | 'comma' | 'semicolon' {
  const sample = lines.slice(0, 5);
  const candidates: Array<{ key: 'tab' | 'comma' | 'semicolon'; char: string }> = [
    { key: 'tab', char: '\t' },
    { key: 'semicolon', char: ';' },
    { key: 'comma', char: ',' },
  ];

  let best = candidates[0];
  let bestScore = -1;
  for (const candidate of candidates) {
    const score = sample.reduce((acc, line) => acc + line.split(candidate.char).length - 1, 0);
    if (score > bestScore) {
      best = candidate;
      bestScore = score;
    }
  }

  return best.key;
}

export function getNonEmptySampleLines(value: string, limit: number): string[] {
  const lines: string[] = [];
  let current = '';

  for (let index = 0; index <= value.length && lines.length < limit; index++) {
    const char = index < value.length ? value[index] : '\n';
    if (char === '\r') {
      continue;
    }

    if (char === '\n') {
      const trimmed = current.trim();
      if (trimmed.length > 0) {
        lines.push(trimmed);
      }
      current = '';
      continue;
    }

    current += char;
  }

  return lines;
}

export function splitLine(line: string, separator: 'tab' | 'comma' | 'semicolon'): string[] {
  const char = separator === 'tab' ? '\t' : separator === 'semicolon' ? ';' : ',';
  const cells: string[] = [];
  let current = '';
  let inQuotes = false;

  for (let i = 0; i < line.length; i++) {
    const ch = line[i];
    if (ch === '"') {
      if (inQuotes && i + 1 < line.length && line[i + 1] === '"') {
        current += '"';
        i += 1;
      } else {
        inQuotes = !inQuotes;
      }
      continue;
    }

    if (!inQuotes && ch === char) {
      cells.push(current.trim());
      current = '';
      continue;
    }

    current += ch;
  }

  cells.push(current.trim());
  return cells;
}
