// Subconjunto de AlertaActiva: sin importar el store, que arrastra la API.
interface AlertaResumible {
  tipo: 'SALDO_BAJO' | 'PLAZO_FIJO_VENCIDO';
  saldo_actual: number;
}

export const esPlazoVencido = (alerta: AlertaResumible): boolean => alerta.tipo === 'PLAZO_FIJO_VENCIDO';

// Un plazo vencido avisa en ambar aunque su cuenta este en negativo: el rojo se
// reserva para las alertas de saldo.
export const esSaldoNegativo = (alerta: AlertaResumible): boolean =>
  !esPlazoVencido(alerta) && alerta.saldo_actual < 0;

export function resumenAlertas(alertas: AlertaResumible[]): string {
  const plazos = alertas.filter(esPlazoVencido).length;
  const negativas = alertas.filter(esSaldoNegativo).length;
  const bajas = alertas.length - plazos - negativas;
  const cuentas = (n: number) => `${n} cuenta${n === 1 ? '' : 's'}`;

  return [
    negativas > 0 ? `${cuentas(negativas)} en negativo` : null,
    bajas > 0 ? `${cuentas(bajas)} bajo mínimo` : null,
    plazos > 0 ? `${plazos} plazo${plazos === 1 ? '' : 's'} vencido${plazos === 1 ? '' : 's'}` : null,
  ].filter(Boolean).join(' · ');
}
