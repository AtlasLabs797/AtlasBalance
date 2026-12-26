import { useEffect, useRef, useState } from 'react';
import { useParams } from 'react-router';
import { EmptyState } from '@/components/common/EmptyState';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { SignedAmount } from '@/components/common/SignedAmount';
import { PeriodoSelector } from '@/components/dashboard/PeriodoSelector';
import api from '@/services/api';
import { usePaisScopeStore } from '@/stores/paisScopeStore';
import type { PeriodoDashboard, TitularConCuentas } from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';
import { formatCurrency, formatDateTime } from '@/utils/formatters';
import { crearSecuenciaPeticion, type SecuenciaPeticion } from '@/utils/peticionSecuencial';
import '@/styles/layout/routes/titular-detail.css';

export default function TitularDetailPage() {
  const { id } = useParams();
  const [data, setData] = useState<TitularConCuentas | null>(null);
  const [periodo, setPeriodo] = useState<PeriodoDashboard>('1m');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const selectedPaisId = usePaisScopeStore((state) => state.selectedPaisId);

  // Una respuesta que llega fuera de orden (el usuario cambia de periodo
  // mientras la peticion esta en vuelo) no debe pisar la vigente ni apagar su
  // estado de carga.
  const secuenciaRef = useRef<SecuenciaPeticion>(crearSecuenciaPeticion());

  useEffect(() => {
    if (!id) return;
    const secuencia = secuenciaRef.current.siguiente();
    setLoading(true);
    setError(null);
    void api.get<TitularConCuentas>(`/extractos/titulares/${id}/cuentas`, {
      params: { periodo, paisId: selectedPaisId || undefined },
    })
      .then((res) => {
        if (!secuenciaRef.current.esActual(secuencia)) return;
        setData(res.data);
      })
      .catch((err) => {
        if (!secuenciaRef.current.esActual(secuencia)) return;
        setError(extractErrorMessage(err, 'No se pudo cargar el titular'));
      })
      .finally(() => {
        if (!secuenciaRef.current.esActual(secuencia)) return;
        setLoading(false);
      });
  }, [id, periodo, selectedPaisId]);

  if (loading) return <PageSkeleton rows={3} />;
  if (error) return <p className="auth-error" role="alert">{error}</p>;
  if (!data) {
    return (
      <EmptyState
        title="No se pudo encontrar el titular."
        subtitle="Vuelve al listado y comprueba que el titular sigue activo."
      />
    );
  }

  return (
    <section className="page-placeholder">
      <header className="dashboard-toolbar page-header">
        <div className="page-header__lead">
          <h1 className="page-header__title">{data.titular_nombre}</h1>
          <p className="page-header__subtitle">Detalle por cuenta</p>
        </div>
        <PeriodoSelector value={periodo} onChange={setPeriodo} />
      </header>
      <div className="dashboard-table-wrap titular-detail-table-wrap">
        <table className="titular-detail-table">
        <caption className="sr-only">Cuentas del titular</caption>
        <thead>
          <tr>
            <th scope="col">Cuenta</th>
            <th scope="col">Divisa</th>
            <th scope="col">Saldo</th>
            <th scope="col">Ingresos período</th>
            <th scope="col">Egresos período</th>
            <th scope="col">Últ. Actualización</th>
          </tr>
        </thead>
        <tbody>
          {data.cuentas.length === 0 ? (
            <tr>
              <td colSpan={6}>Este titular no tiene cuentas visibles en el periodo seleccionado.</td>
            </tr>
          ) : data.cuentas.map((c) => (
            <tr key={c.cuenta_id}>
              <td>{c.cuenta_nombre}</td>
              <td>{c.divisa}</td>
              <td>
                <SignedAmount value={c.saldo_actual}>{formatCurrency(c.saldo_actual, c.divisa)}</SignedAmount>
              </td>
              <td>
                <SignedAmount value={c.ingresos_mes}>{formatCurrency(c.ingresos_mes, c.divisa)}</SignedAmount>
              </td>
              <td>
                <SignedAmount value={c.egresos_mes}>{formatCurrency(c.egresos_mes, c.divisa)}</SignedAmount>
              </td>
              <td>{c.ultima_actualizacion ? formatDateTime(c.ultima_actualizacion) : '—'}</td>
            </tr>
          ))}
        </tbody>
        </table>
      </div>
    </section>
  );
}
