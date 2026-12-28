import { existsSync, mkdirSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Browser, type Page } from '@playwright/test';
import { installMockApi, type MockApiOptions } from './mockApi';

// Foco, teclado y avisos que tienen que sobrevivir a una recarga. Los tests de
// tests/*.test.ts leen el codigo; aqui se comprueba en un navegador real.
// VISUAL_OUT  carpeta de las capturas (por defecto test-results/visual-accesibilidad)
const OUT = process.env.VISUAL_OUT ?? join('test-results', 'visual-accesibilidad');
mkdirSync(OUT, { recursive: true });

function findChromium(): string | undefined {
  if (process.env.VISUAL_CHROMIUM) return process.env.VISUAL_CHROMIUM;
  const base = join(process.env.LOCALAPPDATA ?? '', 'ms-playwright');
  if (!existsSync(base)) return undefined;
  const dirs = readdirSync(base).filter((d) => d.startsWith('chromium_headless_shell-')).sort().reverse();
  for (const d of dirs) {
    const exe = join(base, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe');
    if (existsSync(exe)) return exe;
  }
  return undefined;
}
test.use({ launchOptions: { executablePath: findChromium() } });
test.setTimeout(90_000);

async function open(browser: Browser, opts: { theme?: 'light' | 'dark'; w?: number; h?: number; api?: MockApiOptions } = {}) {
  const { theme = 'light', w = 1440, h = 900, api } = opts;
  const context = await browser.newContext({ viewport: { width: w, height: h }, colorScheme: theme, locale: 'es-ES', reducedMotion: 'reduce' });
  await context.addInitScript((t) => window.localStorage.setItem('theme', t), theme);
  const page = await context.newPage();
  await installMockApi(page, api);
  return { context, page };
}

async function shoot(page: Page, name: string) {
  await page.waitForTimeout(400);
  await page.screenshot({ path: join(OUT, `${name}.png`) });
}

const PALETA = 'Buscar en Atlas Balance';

test('paleta: combobox con teclado, trampa de foco y devolucion al disparador', async ({ browser }) => {
  const { context, page } = await open(browser);
  await page.goto('/cuentas');
  const disparador = page.locator('button.app-search');
  await disparador.click();
  const dialogo = page.getByRole('dialog', { name: PALETA });
  const input = dialogo.getByRole('combobox');
  await expect(input).toBeFocused();
  await expect(input).toHaveAttribute('aria-expanded', 'true');

  const activa = async () => {
    const id = await input.getAttribute('aria-activedescendant');
    expect(id, 'siempre hay una opcion activa').toBeTruthy();
    const opcion = page.locator(`[id="${id}"]`);
    await expect(opcion).toHaveRole('option');
    await expect(opcion).toHaveAttribute('aria-selected', 'true');
    return id;
  };
  const primera = await activa();
  await page.keyboard.press('ArrowDown');
  expect(await activa()).not.toBe(primera);
  await expect(input, 'las flechas no mueven el foco del input').toBeFocused();

  for (const tecla of ['Tab', 'Tab', 'Shift+Tab', 'Shift+Tab', 'Shift+Tab']) {
    await page.keyboard.press(tecla);
    expect(await dialogo.evaluate((el) => el.contains(document.activeElement)), `${tecla} no saca el foco`).toBe(true);
  }
  await shoot(page, 'paleta-light-1440');

  await page.keyboard.press('Escape');
  await expect(dialogo).toBeHidden();
  await expect(disparador, 'Escape devuelve el foco').toBeFocused();

  // Enter navega a la opcion activa y cierra.
  await page.keyboard.press('Control+k');
  await input.fill('auditoria');
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/\/auditoria$/);
  await expect(dialogo).toBeHidden();
  await context.close();
});

test('chat IA: al cerrar, el foco vuelve al boton que lo abre', async ({ browser }) => {
  const { context, page } = await open(browser);
  await page.goto('/cuentas');
  const abrir = page.getByRole('button', { name: 'Abrir chat IA' });
  await abrir.click();
  const chat = page.getByRole('dialog', { name: 'Chat flotante IA' });
  await expect(chat).toBeVisible();
  await chat.getByRole('textbox').first().focus();
  await page.keyboard.press('Escape');
  await expect(chat).toBeHidden();
  await expect(abrir).toBeFocused();
  await context.close();
});

test('tema: nombre estable y estado en aria-pressed', async ({ browser }) => {
  const { context, page } = await open(browser);
  await page.goto('/cuentas');
  const tema = page.getByRole('button', { name: 'Modo oscuro', exact: true });
  await expect(tema).toHaveAttribute('aria-pressed', 'false');
  await tema.click();
  await expect(tema).toHaveAttribute('aria-pressed', 'true');
  await context.close();
});

test('papelera: el mensaje sobrevive a la recarga y el foco no cae al body', async ({ browser }) => {
  const { context, page } = await open(browser);
  await page.goto('/papelera');
  const pestana = page.getByRole('button', { name: 'Titulares', exact: true });
  await pestana.click();
  await expect(pestana).toHaveAttribute('aria-pressed', 'true');
  const restaurar = page.getByRole('button', { name: 'Restaurar Sociedad Archivada Demo' });
  await expect(restaurar).toBeVisible();
  // Tras restaurar, el servidor ya no devuelve la fila.
  await page.route('**/api/titulares?*', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ data: [], total: 0, page: 1, page_size: 50, total_pages: 1 }) }));
  await restaurar.focus();
  await page.keyboard.press('Enter');
  await expect(restaurar).toBeHidden();
  await expect(page.getByRole('status').filter({ hasText: 'restaurado correctamente' })).toBeVisible();
  await expect.poll(() => page.evaluate(() => document.activeElement?.tagName)).not.toBe('BODY');
  await shoot(page, 'papelera-restaurado-light-1440');
  await context.close();
});

test('alertas: crear una alerta por tipo no borra lo escrito en la global', async ({ browser }) => {
  const { context, page } = await open(browser);
  await page.goto('/alertas');
  const global = page.getByLabel('Saldo mínimo global');
  await expect(global).not.toHaveValue('0');
  await global.fill('7777');
  const tarjeta = page.locator('article').filter({ hasText: 'Nueva alerta por tipo de titular' });
  await tarjeta.getByLabel('Saldo mínimo').fill('100');
  const recarga = page.waitForResponse((r) => /\/api\/alertas$/.test(new URL(r.url()).pathname) && r.request().method() === 'GET');
  await tarjeta.getByRole('button', { name: 'Crear alerta' }).click();
  await recarga;
  await expect(page.getByText('Alerta por tipo creada.')).toBeVisible();
  await expect(global).toHaveValue('7777');
  await context.close();
});

test('revision: el aviso de "sin bonificacion" sigue en pantalla tras recargar', async ({ browser }) => {
  const { context, page } = await open(browser);
  const aviso = 'No hay abono del mismo importe.';
  await page.route('**/api/revision/comision/*/verificar-devolucion', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ encontrada: false, message: aviso }) }));
  // El boton solo aparece si el servidor propone un abono candidato.
  await page.route('**/api/revision/comisiones*', async (route) => {
    const fila = {
      extracto_id: '00000000-0000-4000-8000-000000001001', cuenta_id: '00000000-0000-4000-8000-000000000031',
      titular_id: '00000000-0000-4000-8000-000000000021', pais_id: null, titular: 'Empresa Demo SL', cuenta: 'Operativa BBVA',
      fecha: '2026-11-13', monto: -15.5, concepto: 'Comision mantenimiento', estado_devolucion: 'PENDIENTE',
      devolucion_extracto_id: '00000000-0000-4000-8000-000000001010', devolucion_fecha: '2026-11-14', divisa: 'EUR',
    };
    await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ data: [fila], total: 1, page: 1, page_size: 50, total_pages: 1 }) });
  });
  await page.goto('/revision');
  await page.getByRole('button', { name: /^Verificar devolución/ }).click();
  await page.waitForLoadState('networkidle');
  await expect(page.getByRole('alert').filter({ hasText: aviso })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Comisiones', exact: true })).toHaveAttribute('aria-pressed', 'true');
  await shoot(page, 'revision-aviso-light-1440');
  await context.close();
});

test('detalle de cuenta: la columna de seleccion es una sola parada de Tab y se usa con teclado', async ({ browser }) => {
  const { context, page } = await open(browser);
  await page.goto('/cuentas/00000000-0000-4000-8000-000000000031');
  const edicion = page.getByRole('button', { name: 'Edición avanzada' });
  await edicion.click();
  await expect(edicion).toHaveAttribute('aria-pressed', 'true');
  const casillas = page.getByRole('checkbox', { name: /^Seleccionar movimiento \d/ });
  await expect(casillas.first()).toBeVisible();
  const enTab = () => casillas.evaluateAll((els) => els.filter((el) => (el as HTMLElement).tabIndex >= 0).length);
  expect(await enTab()).toBeLessThanOrEqual(1);

  const primeraFila = page.getByRole('row').filter({ has: casillas.first() });
  await primeraFila.getByRole('gridcell').nth(1).focus();
  // El foco se mueve en el siguiente fotograma: se espera antes de cada tecla.
  const segunda = casillas.nth(1);
  const celda = (casilla: typeof segunda) => casilla.locator('xpath=..');
  await page.keyboard.press('ArrowLeft');
  await expect(celda(casillas.first())).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(celda(segunda)).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(segunda).toBeFocused();
  await page.keyboard.press('Space');
  await expect(segunda).toBeChecked();
  expect(await enTab()).toBe(1);
  await shoot(page, 'cuenta-seleccion-light-1440');
  await context.close();
});

for (const caso of [
  { theme: 'light', w: 1440, h: 900 },
  { theme: 'dark', w: 390, h: 844 },
] as const) {
  test(`usuario nuevo: la validacion marca y enfoca el campo (${caso.theme} ${caso.w})`, async ({ browser }) => {
    const { context, page } = await open(browser, caso);
    await page.goto('/usuarios');
    await page.getByRole('button', { name: 'Nuevo usuario' }).click();
    const modal = page.getByRole('dialog', { name: 'Nuevo usuario' });
    const nombre = modal.getByLabel('Nombre completo');
    const guardar = modal.getByRole('button', { name: /guardar|crear/i });
    await guardar.click();
    await expect(nombre).toBeFocused();
    await expect(nombre).toHaveAttribute('aria-invalid', 'true');
    await expect(nombre).toHaveAccessibleDescription(/nombre/i);
    await shoot(page, `usuario-error-${caso.theme}-${caso.w}`);
    await nombre.fill('Prueba');
    await expect(nombre).not.toHaveAttribute('aria-invalid', 'true');
    await guardar.click();
    await expect(modal.getByLabel('Email', { exact: true })).toBeFocused();
    await context.close();
  });
}

// El aviso flota sobre el contenido. Puede cubrir algo que se destapa al
// desplazar, pero nunca la cabecera (donde esta la accion principal) ni el
// final de la pagina.
test('aviso de saldo: no deja ningun control sin poder pulsarse', async ({ browser }) => {
  test.setTimeout(240_000);
  const cta = '00000000-0000-4000-8000-000000000031';
  const rutas = ['/dashboard', '/titulares', '/cuentas', `/cuentas/${cta}`, '/extractos', '/conciliacion', '/revision', '/importacion',
    '/formatos-importacion', '/configuracion', '/backups', '/usuarios', '/auditoria', '/papelera', '/alertas', '/exportaciones'];
  const tapados: string[] = [];
  for (const [w, h] of [[1440, 900], [390, 844]] as const) {
    const { context, page } = await open(browser, { w, h });
    for (const ruta of rutas) {
      await page.goto(ruta);
      await expect(page.locator('.alert-banner')).toBeInViewport({ ratio: 1 });
      await page.waitForTimeout(700);
      for (const donde of ['inicio', 'final'] as const) {
        const lista = await page.evaluate((final) => {
          const contenido = document.querySelector<HTMLElement>('.app-content')!;
          contenido.scrollTop = final ? contenido.scrollHeight : 0;
          window.scrollTo({ top: final ? document.documentElement.scrollHeight : 0, behavior: 'instant' });
          const a = document.querySelector('.alert-banner')!.getBoundingClientRect();
          const raiz = final ? contenido : contenido.querySelector('header');
          return Array.from(raiz?.querySelectorAll('h1, a, button, input, select') ?? [])
            .filter((el) => {
              const c = el.getBoundingClientRect();
              return c.width > 1 && c.left < a.right && c.right > a.left && c.top < a.bottom && c.bottom > a.top;
            })
            .map((el) => `${el.tagName}:${(el.textContent ?? '').trim().slice(0, 24)}`);
        }, donde === 'final');
        tapados.push(...lista.map((el) => `${w} ${ruta} ${donde} ${el}`));
      }
      if (ruta === '/backups' || ruta === '/extractos') await shoot(page, `aviso${ruta.replace('/', '-')}-${w}`);
    }
    await context.close();
  }
  expect(tapados).toEqual([]);
});

// Con el shell a altura de ventana y overflow:hidden, si .app-main crece con el
// contenido no hay nada que desplazar y lo que cae bajo el pliegue se pierde.
for (const [w, h] of [[390, 844], [768, 1024], [1440, 600]] as const) {
  test(`el contenido se puede desplazar hasta el final (${w})`, async ({ browser }) => {
    const { context, page } = await open(browser, { w, h });
    await page.goto('/papelera');
    const ultimo = page.getByRole('button', { name: 'Siguiente' });
    await expect(ultimo).toBeAttached();
    await page.mouse.move(w / 2, h / 2);
    for (let i = 0; i < 6; i += 1) await page.mouse.wheel(0, 500);
    await expect(ultimo).toBeInViewport({ ratio: 1 });
    await context.close();
  });
}

for (const [theme, w] of [['light', 1440], ['dark', 390]] as const) {
  test(`plazo fijo vencido en Alertas, campana y aviso (${theme} ${w})`, async ({ browser }) => {
    const base = { titular_nombre: 'Empresa Demo SL', titular_id: 't1', divisa: 'EUR', saldo_minimo: 0 };
    const { context, page } = await open(browser, {
      theme, w, h: w === 390 ? 844 : 900,
      api: {
        overrides: {
          '/alertas/activas': [
            { ...base, tipo: 'SALDO_BAJO', fecha_vencimiento: null, alerta_id: 'a1', cuenta_id: 'c1', cuenta_nombre: 'Operativa', saldo_actual: -20 },
            { ...base, tipo: 'PLAZO_FIJO_VENCIDO', fecha_vencimiento: '2026-12-20', alerta_id: 'p1', cuenta_id: 'c2', cuenta_nombre: 'Plazo anual', saldo_actual: 30000 },
          ],
        },
      },
    });
    await page.goto('/alertas');
    const fila = page.locator('.alertas-notif-item', { hasText: 'Plazo anual' });
    await expect(fila).toContainText('Plazo fijo vencido');
    await expect(fila).toContainText('20/12/2026');
    await expect(page.locator('.alert-banner')).toContainText('1 cuenta en negativo · 1 plazo vencido');
    await page.locator('.alert-bell-button').click();
    await expect(page.locator('.alert-bell-menu')).toContainText('Plazo fijo vencido el 20/12/2026');
    await page.waitForTimeout(400);
    const menu = await page.locator('.alert-bell-menu').boundingBox();
    expect(menu!.x, 'el menu no se sale por la izquierda').toBeGreaterThanOrEqual(0);
    expect(menu!.x + menu!.width).toBeLessThanOrEqual(w);
    await shoot(page, `plazo-vencido-${theme}-${w}`);
    await context.close();
  });
}

// Importar y confirmar son permisos independientes: cada casilla abre solo lo suyo.
const cuentaImport = (n: number, importar: boolean, confirmar: boolean) => ({
  id: `c${n}`, nombre: `Cuenta ${n}`, titular_nombre: 'Empresa Demo SL', divisa: 'EUR', pais_id: null, es_efectivo: false, tipo_cuenta: 'NORMAL',
  formato_id: 'f1', formato_predefinido: { fecha: 0, concepto: 1, monto: 2, saldo: 3, tipo_monto: 'una_columna', columnas_extra: [] },
  puede_importar: importar, puede_aprobar_importaciones: confirmar,
});
const loteImport = {
  id: 'l1', cuenta_id: 'c2', cuenta_nombre: 'Cuenta 2', usuario_creador_id: 'otro', tipo_origen: 'PEGADO', nombre_archivo: null, tamanio_bytes: 40,
  sha256: 'a'.repeat(64), separador: 'tab', lote_hash: 'b'.repeat(64), estado: 'validado', filas_total: 1, filas_validas: 1, filas_error: 0, filas_advertencia: 0,
  advertencias_aceptadas: false, fecha_creacion: '2026-12-26T10:00:00Z', fecha_confirmacion: null, confirmado_por_id: null, fecha_reversion: null, revertido_por_id: null,
  divisa_mismatch: false, divisa_cuenta: 'EUR', divisa_esperada: null,
};
const detalleImport = {
  lote: loteImport,
  validacion: {
    filas_ok: 1, filas_error: 0, separador_detectado: 'Tabulador', advertencias: [], indices_duplicados: [], errores: [],
    filas: [{ indice: 1, valida: true, errores: [], advertencias: [], datos: { fecha: '26/12/2026', concepto: 'Cobro', monto: '100', saldo: '100' } }],
  },
};

const empleado = (importar: boolean, confirmar: boolean) => ({
  usuario: { id: 'u9', email: 'empleada@atlasbalance.local', nombre_completo: 'Ana Empleada', rol: 'EMPLEADO', activo: true, primer_login: false, puede_usar_ia: false, mfa_enabled: true, mfa_required: false },
  permisos: [{
    puede_ver_cuentas: true, puede_agregar_lineas: false, puede_editar_lineas: false, puede_eliminar_lineas: false, puede_importar: importar,
    puede_ver_dashboard: false, puede_revisar_lineas: false, puede_aprobar_importaciones: confirmar, puede_conciliar: false, puede_cerrar_conciliacion: false,
  }],
});

for (const [theme, w] of [['light', 1440], ['dark', 390]] as const) {
  test(`importacion: solo confirmar (${theme} ${w})`, async ({ browser }) => {
    const { context, page } = await open(browser, {
      theme, w, h: w === 390 ? 844 : 900,
      api: { overrides: {
        '/auth/me': empleado(false, true),
        '/importacion/contexto': { cuentas: [cuentaImport(1, false, true), cuentaImport(2, false, true)] },
        '/importacion/lotes/pendientes': { data: [loteImport], total: 1, page: 1, page_size: 20, total_pages: 1 },
        '/importacion/lotes/l1': detalleImport,
      } },
    });
    await page.route('**/api/importacion/lotes/l1/confirmar', (r) => r.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({ filas_procesadas: 1, filas_importadas: 1, filas_duplicadas: 0, filas_con_error: 0, errores: [], advertencias: [] }),
    }));
    // Un empleado llega desde el menu, no solo por la URL.
    await page.goto('/cuentas');
    await page.locator('a[href="/importacion"]:visible').first().click();
    await expect(page.getByRole('tab', { name: 'Pendientes' })).toHaveAttribute('aria-selected', 'true');
    await expect(page.getByRole('tab', { name: 'Nueva' })).toHaveCount(0);
    await expect(page.getByRole('button', { name: /^Revisar la importación/ }), 'visible sin desplazar la tabla').toBeInViewport({ ratio: 1 });
    await shoot(page, `importacion-pendientes-${theme}-${w}`);
    const descartar = page.getByRole('button', { name: /^Descartar la importación de Cuenta 2/ });
    await expect(descartar).toBeInViewport({ ratio: 1 });
    await descartar.click();
    await shoot(page, `importacion-descartar-${theme}-${w}`);
    const peticion = page.waitForRequest((r) => r.method() === 'POST' && r.url().endsWith('/importacion/lotes/l1/descartar'));
    const recargaLista = page.waitForRequest((r) => r.url().includes('/importacion/lotes/pendientes'));
    await page.getByRole('dialog', { name: 'Descartar importación' }).getByRole('button', { name: 'Descartar' }).click();
    await peticion;
    await recargaLista;
    await page.getByRole('button', { name: /^Revisar la importación de Cuenta 2/ }).click();
    await expect(page.getByText('Cuenta: Empresa Demo SL / Cuenta 2')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Atrás' })).toHaveCount(0);
    await shoot(page, `importacion-confirmar-${theme}-${w}`);
    await page.getByRole('button', { name: 'Confirmar importación' }).click();
    await page.getByRole('button', { name: 'Importar filas' }).click();
    await expect(page.getByText('Importación completada: 1 filas importadas.')).toBeVisible();
    await page.getByRole('button', { name: 'Volver a pendientes' }).click();
    await expect(page.getByRole('heading', { name: 'Pendientes de confirmar' })).toBeVisible();
    // Elegir otra cuenta en el historial no saca de la pestaña.
    await page.getByRole('tab', { name: 'Historial' }).click();
    const recarga = page.waitForResponse((r) => r.url().includes('/importacion/contexto'));
    await page.locator('.import-card select').selectOption('c1');
    await recarga;
    await expect(page.getByRole('heading', { name: 'Historial de lotes' })).toBeVisible();
    await expect(page.getByRole('tab', { name: 'Historial' })).toHaveAttribute('aria-selected', 'true');
    await context.close();
  });

  test(`importacion: solo importar (${theme} ${w})`, async ({ browser }) => {
    const { context, page } = await open(browser, {
      theme, w, h: w === 390 ? 844 : 900,
      api: { overrides: { '/auth/me': empleado(true, false), '/importacion/contexto': { cuentas: [cuentaImport(2, true, false)] } } },
    });
    await page.route('**/api/importacion/lotes', (r) => (r.request().method() === 'POST'
      ? r.fulfill({ status: 201, contentType: 'application/json', body: JSON.stringify({ ...detalleImport, lote: { ...loteImport, usuario_creador_id: 'u9' } }) })
      : r.fallback()));
    await page.goto('/importacion');
    await expect(page.getByRole('tab', { name: 'Pendientes' })).toHaveCount(0);
    await page.getByLabel(/^Datos/).fill('26/12/2026\tCobro\t100\t100');
    await page.getByRole('button', { name: 'Validar datos' }).click();
    await expect(page.getByText(/^Lote guardado\. Los movimientos aún no están en la cuenta/)).toBeVisible();
    await expect(page.getByRole('button', { name: 'Confirmar importación' })).toHaveCount(0);
    await expect(page.getByLabel('Importar fila 1')).toBeDisabled();
    await shoot(page, `importacion-solo-importar-${theme}-${w}`);
    // El autor puede descartar su lote; vuelve a «Nueva» con lo que habia pegado.
    await page.getByRole('button', { name: 'Descartar' }).click();
    await page.getByRole('dialog').getByRole('button', { name: 'Descartar' }).click();
    await expect(page.getByRole('tab', { name: 'Nueva' })).toHaveAttribute('aria-selected', 'true');
    await expect(page.getByLabel(/^Datos/)).toHaveValue(/Cobro/);
    await context.close();
  });
}
