import { existsSync, mkdirSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { installMockApi } from './mockApi';

// V-03.04: panel "Conexiones de IA" (Configuracion > Revision e IA) con la API
// simulada. Comprueba el comportamiento y deja capturas en VISUAL_OUT.
const OUT = process.env.VISUAL_OUT ?? join('test-results', 'visual-ia');
mkdirSync(OUT, { recursive: true });

function findChromium(): string | undefined {
  if (process.env.VISUAL_CHROMIUM) return process.env.VISUAL_CHROMIUM;
  const base = join(process.env.LOCALAPPDATA ?? '', 'ms-playwright');
  if (!existsSync(base)) return undefined;
  return readdirSync(base)
    .filter((d) => d.startsWith('chromium_headless_shell-'))
    .sort()
    .reverse()
    .map((d) => join(base, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe'))
    .find(existsSync);
}
test.use({ launchOptions: { executablePath: findChromium() }, locale: 'es-ES' });
test.setTimeout(120_000);

const modelo = (id: string, niveles: string[], origen = 'proveedor') => ({
  id, nombre: id, context_length: 200000, niveles_pensamiento: niveles, origen_niveles: origen,
});

function conexion(id: string, cambios: Record<string, unknown> = {}) {
  return {
    id, nombre: `Conexion ${id}`, proveedor: 'OPENAI', proveedor_nombre: 'OpenAI', tipo_autenticacion: 'api_key',
    estado: 'conectada', activa: false,
    modelos: [modelo('gpt-5', ['low', 'high']), modelo('gpt-4o', [], 'desconocido')],
    modelos_actualizados_en: '2026-12-27T10:00:00Z', fecha_creacion: '2026-12-01T10:00:00Z', ...cambios,
  };
}

async function abrir(page: Page, conexiones?: unknown[]) {
  await installMockApi(page, conexiones
    ? {
        overrides: {
          '/ia/conexiones': {
            conexiones,
            proveedores: [
              { id: 'CHATGPT', nombre: 'ChatGPT', tipo_autenticacion: 'oauth', requiere_url: false },
              { id: 'OPENAI', nombre: 'OpenAI', tipo_autenticacion: 'api_key', requiere_url: false },
              { id: 'PERSONALIZADO', nombre: 'Otro (compatible con OpenAI)', tipo_autenticacion: 'api_key', requiere_url: true },
            ],
          },
        },
      }
    : {});
  await page.goto('/configuracion');
  await page.locator('#config-tab-revision-ia').click();
  await expect(page.getByRole('heading', { name: 'Conexiones de IA', exact: true })).toBeVisible();
}

const tarjeta = (page: Page, nombre: string) =>
  page.locator('article').filter({ has: page.getByRole('heading', { name: nombre, exact: true }) });

for (const [tema, ancho] of [['light', 1440], ['dark', 1440], ['light', 390], ['dark', 390]] as const) {
  test(`captura del panel ${tema} ${ancho}`, async ({ page }) => {
    await page.setViewportSize({ width: ancho, height: 2600 });
    await page.emulateMedia({ colorScheme: tema, reducedMotion: 'reduce' });
    await page.addInitScript((t) => window.localStorage.setItem('theme', t), tema);
    await abrir(page);
    await expect(page.locator('article').first()).toBeVisible();
    await page.locator('section[aria-labelledby="ia-conexiones-titulo"]').screenshot({ path: join(OUT, `ia-panel-${tema}-${ancho}.png`) });
    const desborde = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    expect(desborde, 'sin scroll horizontal').toBeLessThanOrEqual(0);
  });
}

test('activar una conexion quita "En uso" de la anterior', async ({ page }) => {
  await abrir(page, [conexion('a', { activa: true }), conexion('b')]);
  await page.route('**/api/ia/conexiones/b/activar', (r) => r.fulfill({ json: conexion('b', { activa: true }) }));
  await tarjeta(page, 'Conexion b').getByRole('button', { name: /Usar esta conexión/ }).click();
  await expect(tarjeta(page, 'Conexion b').getByText('En uso', { exact: true })).toBeVisible();
  await expect(tarjeta(page, 'Conexion a').getByText('En uso', { exact: true })).toHaveCount(0);
});

test('la tarjeta no tiene selector de modelo ni Guardar, y activa sin modelo', async ({ page }) => {
  await abrir(page, [conexion('a')]);
  const a = tarjeta(page, 'Conexion a');
  await expect(a.getByRole('combobox')).toHaveCount(0);
  await expect(a.getByRole('button', { name: /Guardar/ })).toHaveCount(0);
  await expect(a.getByText('Personal', { exact: true })).toHaveCount(0);
  // Activar ya no exige modelo: se puede usar la conexion directamente.
  await page.route('**/api/ia/conexiones/a/activar', (r) => r.fulfill({ json: conexion('a', { activa: true }) }));
  await expect(a.getByRole('button', { name: /Usar esta conexión/ })).toBeEnabled();
  await a.getByRole('button', { name: /Usar esta conexión/ }).click();
  await expect(a.getByText('En uso', { exact: true })).toBeVisible();
});

test('la tarjeta lista los modelos detectados con sus niveles', async ({ page }) => {
  await abrir(page, [conexion('a')]);
  const a = tarjeta(page, 'Conexion a');
  await a.getByText('Ver modelos y niveles de pensamiento').click();
  await expect(a.getByText('gpt-4o', { exact: true })).toBeVisible();
  await expect(a.getByText('Solo automático', { exact: true })).toBeVisible();
  await expect(a.getByText('Esfuerzo bajo, Esfuerzo alto', { exact: true })).toBeVisible();
});

test('anadir un proveedor personalizado pide la direccion y admite clave vacia', async ({ page }) => {
  await abrir(page, []);
  let cuerpo: unknown;
  await page.route('**/api/ia/conexiones', (r) => {
    if (r.request().method() !== 'POST') return r.fallback();
    cuerpo = r.request().postDataJSON();
    return r.fulfill({ status: 201, json: conexion('nueva') });
  });
  await page.getByRole('button', { name: 'Añadir clave API' }).click();
  const dialogo = page.getByRole('dialog', { name: 'Añadir clave API' });
  await dialogo.getByRole('combobox', { name: /Proveedor/ }).selectOption('PERSONALIZADO');
  await dialogo.screenshot({ path: join(OUT, 'ia-modal-proveedor.png') });
  await dialogo.getByLabel(/Dirección base/).fill('http://localhost:11434/v1/');
  await dialogo.getByRole('button', { name: 'Conectar y detectar modelos' }).click();
  await expect(tarjeta(page, 'Conexion nueva')).toBeVisible();
  expect(cuerpo).toEqual({ proveedor: 'PERSONALIZADO', api_key: '', base_url: 'http://localhost:11434/v1/' });
});

test('ChatGPT abre la pestana de OpenAI y completa con la direccion pegada', async ({ page, context }) => {
  await abrir(page, []);
  await context.route('https://auth.openai.com/**', (r) => r.fulfill({ contentType: 'text/html', body: '<title>login</title>' }));
  await page.route('**/api/ia/conexiones/chatgpt/iniciar', (r) =>
    r.fulfill({ json: { url: 'https://auth.openai.com/api/accounts/authorize?state=x', expira_en: '2026-12-27T20:00:00Z' } }));
  let cuerpo: unknown;
  await page.route('**/api/ia/conexiones/chatgpt/completar', (r) => {
    cuerpo = r.request().postDataJSON();
    return r.fulfill({ json: conexion('gpt', { proveedor: 'CHATGPT', tipo_autenticacion: 'oauth' }) });
  });
  await page.getByRole('button', { name: 'Continuar con ChatGPT' }).click();
  const dialogo = page.getByRole('dialog', { name: 'Continuar con ChatGPT' });
  await dialogo.screenshot({ path: join(OUT, 'ia-modal-chatgpt.png') });
  const [popup] = await Promise.all([page.waitForEvent('popup'), dialogo.getByRole('button', { name: 'Abrir ChatGPT' }).click()]);
  await popup.waitForURL(/auth\.openai\.com/);
  expect(await popup.evaluate(() => window.opener)).toBeNull();
  await dialogo.getByLabel('Dirección de la pestaña').fill('http://127.0.0.1:1455/auth/callback?code=c&state=x');
  await dialogo.getByRole('button', { name: 'Completar conexión' }).click();
  await expect(tarjeta(page, 'Conexion gpt')).toBeVisible();
  expect(cuerpo).toEqual({ callback_url: 'http://127.0.0.1:1455/auth/callback?code=c&state=x' });
});

test('eliminar: si falla, la conexion sigue y se ve el error', async ({ page }) => {
  await abrir(page, [conexion('a')]);
  await page.route('**/api/ia/conexiones/a', (r) => r.fulfill({ status: 400, json: { error: 'No se pudo eliminar.' } }));
  await tarjeta(page, 'Conexion a').getByRole('button', { name: /Eliminar/ }).click();
  await page.getByRole('alertdialog').or(page.getByRole('dialog')).getByRole('button', { name: 'Eliminar conexión' }).click();
  await expect(page.getByText('No se pudo eliminar.').first()).toBeVisible();
  await expect(tarjeta(page, 'Conexion a')).toBeVisible();
});

test('tokens de Agent Harness: quitar la anonimizacion pide confirmacion', async ({ page }) => {
  await installMockApi(page);
  await page.setViewportSize({ width: 1440, height: 1400 });
  await page.goto('/configuracion');
  await page.locator('#config-tab-integraciones').click();
  await expect(page.getByRole('heading', { name: 'Tokens Agent Harness' })).toBeVisible();
  let cuerpo: unknown;
  await page.route('**/api/integraciones/tokens/*/anonimizacion', (r) => {
    cuerpo = r.request().postDataJSON();
    return r.fulfill({ json: {} });
  });
  await page.screenshot({ path: join(OUT, 'tokens-light-1440.png') });
  await page.getByRole('button', { name: /^Mostrar nombres reales del token/ }).first().click();
  expect(cuerpo, 'no se envia nada antes de confirmar').toBeUndefined();
  await page.getByRole('alertdialog').or(page.getByRole('dialog')).getByRole('button', { name: 'Mostrar nombres reales' }).click();
  await expect.poll(() => cuerpo).toEqual({ anonimizar_nombres: false });
});
