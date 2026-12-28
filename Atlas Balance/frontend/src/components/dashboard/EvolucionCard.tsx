import { lazy, Suspense } from 'react';
import type { DashboardChartColors, DashboardPuntoEvolucion } from '@/types';
import { DivisasSinTipoCambioAviso } from '@/components/dashboard/DivisasSinTipoCambioAviso';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { avisoDivisasYaMostrado } from '@/utils/dashboardDivisasSinTipoCambio';
import { formatDate } from '@/utils/formatters';

const EvolucionChart = lazy(() =>
  import('./EvolucionChart').then((module) => ({ default: module.EvolucionChart }))
);

interface EvolucionCardProps {
  puntos: DashboardPuntoEvolucion[];
  divisa: string;
  colors: DashboardChartColors;
  divisasSinTipoCambio?: string[] | null;
  // Divisas de las que la pagina ya avisa: no se repite el mismo aviso aqui.
  divisasYaAvisadas?: string[] | null;
}

// Tarjeta "Evolución" del dashboard de titulares y de cuentas: mismo marcado en
// ambas paginas. El grafico sigue cargandose bajo demanda (lazy + Suspense).
export function EvolucionCard({
  puntos,
  divisa,
  colors,
  divisasSinTipoCambio,
  divisasYaAvisadas,
}: EvolucionCardProps) {
  const avisoRepetido = avisoDivisasYaMostrado(divisasSinTipoCambio, divisasYaAvisadas);

  return (
    <section className="dashboard-card titulares-evolucion-card">
      <header className="dashboard-card-header">
        <h3>Evolución</h3>
        <span className="dashboard-subtitle">Último punto: {puntos.length ? formatDate(puntos[puntos.length - 1].fecha) : 'Sin dato'}</span>
      </header>
      {avisoRepetido ? null : <DivisasSinTipoCambioAviso divisas={divisasSinTipoCambio} />}
      <Suspense fallback={<PageSkeleton variant="inline" label="Cargando evolución..." />}>
        <EvolucionChart
          points={puntos}
          divisa={divisa}
          colors={colors}
        />
      </Suspense>
    </section>
  );
}
