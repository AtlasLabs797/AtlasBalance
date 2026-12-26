import assert from 'node:assert/strict';
import test from 'node:test';
import { QueryClient } from '@tanstack/react-query';
import { mutationInvalidation } from '../src/queries/invalidation.js';
import { esSaldoNegativo, resumenAlertas } from '../src/utils/alertasActivas.js';

const saldo = (saldo_actual: number) => ({ tipo: 'SALDO_BAJO' as const, saldo_actual });
const plazo = (saldo_actual = 1000) => ({ tipo: 'PLAZO_FIJO_VENCIDO' as const, saldo_actual });

test('el aviso cuenta por separado negativos, bajo minimo y plazos vencidos', () => {
  assert.equal(resumenAlertas([saldo(10)]), '1 cuenta bajo mínimo');
  assert.equal(resumenAlertas([plazo()]), '1 plazo vencido');
  assert.equal(
    resumenAlertas([saldo(-1), saldo(10), saldo(20), plazo(), plazo()]),
    '1 cuenta en negativo · 2 cuentas bajo mínimo · 2 plazos vencidos',
  );
});

test('un plazo vencido no pone el aviso en rojo', () => {
  assert.equal(esSaldoNegativo(plazo(-5)), false);
  assert.equal(esSaldoNegativo(saldo(-5)), true);
});

test('guardar una cuenta refresca los totales del dashboard y las alertas', async () => {
  const qc = new QueryClient();
  qc.setQueryData(['dashboard', 'principal'], {});
  qc.setQueryData(['alertas', 'activas'], []);
  await mutationInvalidation.cuentaUpdate(qc);
  assert.equal(qc.getQueryState(['dashboard', 'principal'])?.isInvalidated, true);
  assert.equal(qc.getQueryState(['alertas', 'activas'])?.isInvalidated, true);
  qc.clear();
});
