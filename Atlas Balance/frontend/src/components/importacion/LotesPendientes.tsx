import { useEffect, useState } from 'react';
import { EmptyState } from '@/components/common/EmptyState';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { Pagination } from '@/components/common/Pagination';
import api from '@/services/api';
import type { ImportacionLote, PaginatedResponse } from '@/types';
import { getApiErrorMessage } from '@/utils/importacion';

interface LotesPendientesProps {
  paisId: string | null;
  abriendo: boolean;
  onAbrir: (lote: ImportacionLote) => void;
  /** Devuelve true si el lote ya no esta pendiente. */
  onDescartar: (lote: ImportacionLote) => Promise<boolean>;
}

const PAGE_SIZE = 20;

/**
 * Lotes validados sin confirmar de todas las cuentas en las que el usuario puede
 * confirmar importaciones. Se vuelve a pedir cada vez que se abre la pestaña.
 */
export function LotesPendientes({ paisId, abriendo, onAbrir, onDescartar }: LotesPendientesProps) {
  const [page, setPage] = useState(1);
  const [intento, setIntento] = useState(0);
  const [resultado, setResultado] = useState<PaginatedResponse<ImportacionLote> | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let mounted = true;
    const load = async () => {
      setError(null);
      try {
        const { data } = await api.get<PaginatedResponse<ImportacionLote>>('/importacion/lotes/pendientes', {
          params: { paisId: paisId || undefined, page, pageSize: PAGE_SIZE },
        });
        if (!mounted) return;
        // Al descartar el ultimo de la pagina final, se retrocede una.
        if (page > 1 && (data.data ?? []).length === 0) {
          setPage(page - 1);
          return;
        }
        setResultado(data);
      } catch (err: unknown) {
        if (mounted) setError(getApiErrorMessage(err, 'No se pudieron cargar las importaciones pendientes. Revisa la conexión con el servidor e inténtalo de nuevo.'));
      }
    };

    void load();
    return () => {
      mounted = false;
    };
  }, [paisId, page, intento]);

  if (error) {
    return (
      <EmptyState
        headingLevel="h2"
        variant="error"
        title="No se pudieron cargar los pendientes."
        subtitle={error}
        primaryAction={<button type="button" onClick={() => setIntento((n) => n + 1)}>Reintentar</button>}
      />
    );
  }

  if (!resultado) {
    return <PageSkeleton variant="table" rows={3} columns={5} label="Cargando importaciones pendientes..." />;
  }

  const lotes = resultado.data ?? [];
  if (lotes.length === 0) {
    return (
      <EmptyState
        headingLevel="h2"
        title="No hay importaciones pendientes."
        subtitle="Cuando alguien prepare una importación en una de tus cuentas, aparecerá aquí para que la confirmes."
      />
    );
  }

  return (
    <>
      <h2>Pendientes de confirmar</h2>
      <div className="import-validation-table-wrap">
        <table className="import-validation-table import-pending-table">
          <caption className="sr-only">Importaciones pendientes de confirmar</caption>
          <thead>
            <tr>
              <th scope="col">Cuenta y fecha</th>
              {/* Segunda columna a proposito: en movil la tabla se desplaza y la accion debe verse. */}
              <th scope="col">Acción</th>
              <th scope="col">Filas válidas</th>
              <th scope="col">Avisos</th>
              <th scope="col">Origen</th>
            </tr>
          </thead>
          <tbody>
            {lotes.map((lote) => {
              const fecha = new Date(lote.fecha_creacion).toLocaleString(undefined, { dateStyle: 'short', timeStyle: 'short' });
              return (
                <tr key={lote.id}>
                  <td>
                    <strong>{lote.cuenta_nombre ?? '\u2014'}</strong>
                    <br />
                    {fecha}
                  </td>
                  <td>
                    <div className="import-pending-actions">
                      <button
                        type="button"
                        className="button-secondary"
                        disabled={abriendo}
                        aria-label={`Revisar la importación de ${lote.cuenta_nombre ?? 'la cuenta'} del ${fecha}`}
                        onClick={() => onAbrir(lote)}
                      >
                        Revisar
                      </button>
                      <button
                        type="button"
                        className="button-secondary"
                        disabled={abriendo}
                        aria-label={`Descartar la importación de ${lote.cuenta_nombre ?? 'la cuenta'} del ${fecha}`}
                        onClick={async () => {
                          if (await onDescartar(lote)) setIntento((n) => n + 1);
                        }}
                      >
                        Descartar
                      </button>
                    </div>
                  </td>
                  <td>{lote.filas_validas}/{lote.filas_total}</td>
                  <td>{lote.filas_advertencia}</td>
                  <td>{lote.tipo_origen}{lote.nombre_archivo ? ` / ${lote.nombre_archivo}` : ''}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
      {resultado.total_pages > 1 && (
        <Pagination
          label={<>Página {resultado.page} / {resultado.total_pages}</>}
          onPrev={() => setPage((actual) => Math.max(1, actual - 1))}
          onNext={() => setPage((actual) => Math.min(resultado.total_pages, actual + 1))}
          prevDisabled={resultado.page <= 1}
          nextDisabled={resultado.page >= resultado.total_pages}
        />
      )}
    </>
  );
}
