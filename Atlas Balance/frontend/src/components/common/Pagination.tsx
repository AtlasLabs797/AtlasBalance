import type { ReactNode } from 'react';
import { PageSizeSelect } from '@/components/common/PageSizeSelect';

interface PaginationPageSize {
  value: number;
  options: number[];
  ariaLabel?: string;
  onChange: (next: number) => void;
}

interface PaginationProps {
  /** Contenido del <span> central (texto de pagina y total). */
  label: ReactNode;
  onPrev: () => void;
  onNext: () => void;
  prevDisabled: boolean;
  nextDisabled: boolean;
  /** Clase del contenedor; por defecto la barra comun `users-pagination`. */
  className?: string;
  ariaLabel?: string;
  /** Selector de tamano de pagina; si no se pasa, no se pinta. */
  pageSize?: PaginationPageSize;
}

// Barra de paginacion comun: mismo marcado (div.users-pagination > button,
// span, button y, opcionalmente, PageSizeSelect) que ya pintaban las paginas.
export function Pagination({
  label,
  onPrev,
  onNext,
  prevDisabled,
  nextDisabled,
  className = 'users-pagination',
  ariaLabel,
  pageSize,
}: PaginationProps) {
  return (
    <div className={className} aria-label={ariaLabel}>
      <button type="button" onClick={onPrev} disabled={prevDisabled}>
        Anterior
      </button>
      <span>{label}</span>
      <button type="button" onClick={onNext} disabled={nextDisabled}>
        Siguiente
      </button>
      {pageSize ? (
        <PageSizeSelect
          value={pageSize.value}
          options={pageSize.options}
          ariaLabel={pageSize.ariaLabel}
          onChange={pageSize.onChange}
        />
      ) : null}
    </div>
  );
}
