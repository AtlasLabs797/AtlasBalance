import { lazy, Suspense } from 'react';
import type { DashboardChartColors, DashboardPuntoEvolucion } from '@/types';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { formatDate } from '@/utils/formatters';

const EvolucionChart = lazy(() =>
  import('./EvolucionChart').then((module) => ({ default: module.EvolucionChart }))
);

interface EvolucionCardProps {
  puntos: DashboardPuntoEvolucion[];
  divisa: string;
  colors: DashboardChartColors;
}

// Tarjeta "Evolución" del dashboard de titulares y de cuentas: mismo marcado en
// ambas paginas. El grafico sigue cargandose bajo demanda (lazy + Suspense).
export function EvolucionCard({ puntos, divisa, colors }: EvolucionCardProps) {
  return (
    <section className="dashboard-card titulares-evolucion-card">
      <header className="dashboard-card-header">
        <h3>Evolución</h3>
        <span className="dashboard-subtitle">Último punto: {puntos.length ? formatDate(puntos[puntos.length - 1].fecha) : 'Sin dato'}</span>
      </header>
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
