import { existsSync, mkdirSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { installMockApi } from './mockApi';

// V-03.04: eleccion de modelo y esfuerzo en la caja del chat con la API
// simulada. El modelo y el esfuerzo salen de Configuracion: aqui solo se
// comprueba que se eligen en el chat, que se envian en el POST /ia/chat y que
// la eleccion se recuerda en este navegador.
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

const modelo = (id: string, nombre: string, niveles: string[], gratuito = false) => ({
  id, nombre, niveles_pensamiento: niveles, nivel_predeterminado: niveles[0] ?? 'auto', gratuito,
});

function configIa(over: Record<string, unknown> = {}) {
  return {
    provider: 'OPENROUTER', model: 'prov/modelo-a', conexion_nombre: 'OpenRouter corporativo', usa_plan_chatgpt: false,
    habilitada: true, usuario_puede_usar: true, configurada: true, mensaje_estado: 'Asistente listo',
    permite_retencion_datos: true,
    modelos: [
      modelo('prov/modelo-a', 'Modelo A', ['low', 'high']),
      modelo('prov/modelo-b', 'Modelo B', ['on']),
    ],
    requests_mes_usuario: 0, tokens_entrada_mes_usuario: 0, tokens_salida_mes_usuario: 0,
    presupuesto_mensual_usuario_eur: 5, coste_mes_usuario_estimado_eur: 0,
    ...over,
  };
}

async function abrir(page: Page, config: unknown) {
  await installMockApi(page, { overrides: { '/ia/config': config } });
  await page.goto('/ia');
  await expect(page.getByRole('button', { name: 'Modelo de IA' })).toBeVisible();
}

const botonModelo = (page: Page) => page.getByRole('button', { name: 'Modelo de IA' });
const botonEsfuerzo = (page: Page) => page.getByRole('button', { name: 'Modo de pensamiento' });
const desplegableModelos = (page: Page) => page.getByRole('group', { name: 'Modelo de IA' });

async function elegirModelo(page: Page, nombre: string) {
  await botonModelo(page).click();
  await desplegableModelos(page).getByRole('option', { name: new RegExp(nombre) }).click();
}

async function elegirEsfuerzo(page: Page, etiqueta: string) {
  await botonEsfuerzo(page).click();
  await page.getByRole('menuitemradio', { name: etiqueta }).click();
}

test('elegir modelo y esfuerzo se envia en el cuerpo de POST /ia/chat', async ({ page }) => {
  await abrir(page, configIa());
  let cuerpo: unknown;
  await page.route('**/api/ia/chat', (r) => {
    cuerpo = r.request().postDataJSON();
    return r.fulfill({
      json: {
        respuesta: 'El último gasto fue de 120,00 EUR.', provider: 'OPENROUTER', model: 'prov/modelo-b',
        movimientos_analizados: 12, tokens_entrada_estimados: 900, tokens_salida_estimados: 120,
        coste_estimado_eur: 0.0012, aviso_presupuesto: false, aviso: null, origen: 'proveedor',
        opciones_aclaracion: null, thinking_mode_aplicado: 'on',
      },
    });
  });

  await expect(botonModelo(page)).toHaveAttribute('title', 'Modelo A');
  await elegirModelo(page, 'Modelo B');
  await expect(botonModelo(page)).toHaveAttribute('title', 'Modelo B');
  // Modelo B solo admite "on": el esfuerzo vuelve a Auto.
  await elegirEsfuerzo(page, 'Pensamiento activado');
  await expect(botonEsfuerzo(page)).toHaveText(/Activado/);

  await page.getByLabel('Pregunta para la IA financiera').fill('¿Cuál fue el último gasto?');
  await page.getByLabel('Pregunta para la IA financiera').press('Enter');
  await expect.poll(() => cuerpo).toEqual({
    pregunta: '¿Cuál fue el último gasto?',
    model: 'prov/modelo-b',
    thinking_mode: 'on',
  });
  await expect(page.getByText('El último gasto fue de 120,00 EUR.')).toBeVisible();
});

test('cambiar a un modelo que no admite el nivel vuelve a Auto', async ({ page }) => {
  await abrir(page, configIa());
  await elegirEsfuerzo(page, 'Esfuerzo alto');
  await expect(botonEsfuerzo(page)).toHaveText(/Alto/);
  await elegirModelo(page, 'Modelo B');
  await expect(botonEsfuerzo(page)).toHaveText(/Auto/);
});

test('la eleccion sobrevive a recargar la pagina', async ({ page }) => {
  await abrir(page, configIa());
  await elegirModelo(page, 'Modelo A');
  await elegirEsfuerzo(page, 'Esfuerzo alto');
  await page.reload();
  await expect(page.getByRole('button', { name: 'Modelo de IA' })).toHaveAttribute('title', 'Modelo A');
  await expect(botonEsfuerzo(page)).toHaveText(/Alto/);
});

test('sin modelo no se puede enviar y se avisa', async ({ page }) => {
  await abrir(page, configIa({ model: '', modelos: [] }));
  let cuerpo: unknown;
  await page.route('**/api/ia/chat', (r) => {
    cuerpo = r.request().postDataJSON();
    return r.fulfill({ json: {} });
  });

  await expect(botonModelo(page)).toHaveAttribute('title', 'Elige un modelo');
  await expect(page.getByText('Elige un modelo para empezar.', { exact: true })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Enviar pregunta a IA' })).toBeDisabled();
  await expect(page.getByRole('button', { name: '¿Cuál fue el último gasto?' })).toBeDisabled();

  const caja = page.getByLabel('Pregunta para la IA financiera');
  await caja.fill('¿Cuál fue el último gasto?');
  await caja.press('Enter');
  await expect(page.getByRole('button', { name: 'Enviar pregunta a IA' })).toBeDisabled();
  await page.waitForTimeout(300);
  expect(cuerpo, 'sin modelo no sale ninguna peticion').toBeUndefined();
});

test('con 40 modelos hay buscador y filtra por nombre o id', async ({ page }) => {
  const modelos = Array.from({ length: 40 }, (_, i) =>
    modelo(`prov/modelo-${i}`, `Modelo ${i}`, ['low'], i % 5 === 0));
  await abrir(page, configIa({ model: 'prov/modelo-0', modelos }));

  await botonModelo(page).click();
  const dialogo = desplegableModelos(page);
  const buscador = dialogo.getByLabel('Buscar modelo');
  await expect(buscador).toBeVisible();
  // El foco automatico al abrir cae en el buscador.
  await expect(buscador).toBeFocused();
  await expect(dialogo.getByRole('option')).toHaveCount(40);

  await buscador.fill('modelo-3');
  await expect(dialogo.getByRole('option')).toHaveCount(11);

  await buscador.fill('zzz');
  await expect(dialogo.getByText('Sin resultados')).toBeVisible();
  await expect(dialogo.getByRole('option')).toHaveCount(0);

  // Escape cierra y devuelve el foco al boton.
  await buscador.press('Escape');
  await expect(dialogo).toHaveCount(0);
  await expect(botonModelo(page)).toBeFocused();
});

test('el desplegable se maneja con flechas y Enter', async ({ page }) => {
  await abrir(page, configIa());
  await botonModelo(page).click();
  const dialogo = desplegableModelos(page);
  await dialogo.getByRole('listbox').press('ArrowDown');
  await dialogo.getByRole('listbox').press('Enter');
  await expect(dialogo).toHaveCount(0);
  await expect(botonModelo(page)).toHaveAttribute('title', 'Modelo B');
});

for (const [tema, ancho] of [['light', 1440], ['dark', 1440], ['light', 390], ['dark', 390]] as const) {
  test(`captura del desplegable de modelos ${tema} ${ancho}`, async ({ page }) => {
    const modelos = Array.from({ length: 40 }, (_, i) =>
      modelo(`prov/modelo-${i}`, `Modelo ${i}`, ['low'], i % 5 === 0));
    await page.setViewportSize({ width: ancho, height: 900 });
    await page.emulateMedia({ colorScheme: tema, reducedMotion: 'reduce' });
    await page.addInitScript((t) => window.localStorage.setItem('theme', t), tema);
    await abrir(page, configIa({ model: 'prov/modelo-0', modelos }));

    await botonModelo(page).click();
    const dialogo = desplegableModelos(page);
    await expect(dialogo).toBeVisible();
    const caja = await dialogo.boundingBox();
    expect(caja, 'el desplegable se pinta').not.toBeNull();
    expect(caja!.x).toBeGreaterThanOrEqual(0);
    expect(caja!.x + caja!.width).toBeLessThanOrEqual(ancho);
    const desborde = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    expect(desborde, 'sin scroll horizontal').toBeLessThanOrEqual(0);
    await page.screenshot({ path: join(OUT, `ia-modelos-${tema}-${ancho}.png`) });
  });
}
