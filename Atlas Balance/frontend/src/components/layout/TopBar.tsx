import { lazy, Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { useLocation, useNavigate } from 'react-router';
import { X } from 'lucide-react';
import { IconAiFace, IconMenu, IconMoon, IconSalir, IconSun } from '@/components/Icons';
import { AlertBell } from '@/components/layout/AlertBell';
import { CommandPalette } from '@/components/layout/CommandPalette';
import { navigationGroups, navigationItems } from '@/utils/navigation';
import api, { clearSessionState } from '@/services/api';
import { useAiChatStore } from '@/stores/aiChatStore';
import { useIaAvailabilityStore } from '@/stores/iaAvailabilityStore';
import { useUiStore } from '@/stores/uiStore';

const AiChatPanel = lazy(() =>
  import('@/components/ia/AiChatPanel').then((module) => ({ default: module.AiChatPanel }))
);

export function TopBar() {
  const navigate = useNavigate();
  const location = useLocation();
  const theme = useUiStore((state) => state.theme);
  const sidebarCollapsed = useUiStore((state) => state.sidebarCollapsed);
  const blockingOverlayCount = useUiStore((state) => state.blockingOverlayCount);
  const aiLoading = useAiChatStore((state) => state.loading);
  const toggleTheme = useUiStore((state) => state.toggleTheme);
  const toggleSidebar = useUiStore((state) => state.toggleSidebar);
  const aiAvailable = useIaAvailabilityStore((state) => state.available);
  const [chatOpen, setChatOpen] = useState(false);
  const [paletteOpen, setPaletteOpen] = useState(false);
  const chatButtonRef = useRef<HTMLButtonElement>(null);
  const shortcutLabel = typeof navigator !== 'undefined' && /Mac|iPhone|iPad/.test(navigator.platform)
    ? '⌘K'
    : 'Ctrl K';

  // H4: el topbar muestra el grupo de navegacion como contexto ("Operación",
  // "Control", "Sistema") y no el nombre de la pagina, que ya lo da el h1.
  const sectionLabel = useMemo(() => {
    const match = navigationItems
      .filter((item) => location.pathname === item.to || location.pathname.startsWith(`${item.to}/`))
      .sort((a, b) => b.to.length - a.to.length)[0];

    return match ? navigationGroups[match.group].label : 'Atlas Balance';
  }, [location.pathname]);
  const isIaPage = location.pathname === '/ia';

  const handleLogout = async () => {
    try {
      await api.post('/auth/logout');
    } catch {
      // no-op
    } finally {
      // V-02.08: clearSessionState() tambien vacia el chat IA y el pais-scope
      // (logout() por si solo no lo hacia), evitando que el siguiente usuario
      // que abra sesion en la misma pestana vea datos financieros ajenos.
      clearSessionState();
      navigate('/login', { replace: true });
    }
  };

  useEffect(() => {
    if (!aiAvailable || blockingOverlayCount > 0 || isIaPage) {
      setChatOpen(false);
    }
  }, [aiAvailable, blockingOverlayCount, isIaPage]);

  // Al cerrar el chat el foco vuelve al boton que lo abre. El boton se
  // desmonta con el widget (IA no disponible, pagina /ia o un overlay
  // bloqueante): en ese caso no hay nada que enfocar.
  const closeChat = () => {
    setChatOpen(false);
    chatButtonRef.current?.focus();
  };

  // Atajo global del buscador. Cmd+K en Mac, Ctrl+K en el resto.
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        setPaletteOpen((open) => !open);
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, []);

  return (
    <>
      <header className="app-topbar">
        <div className="app-topbar-title">
          <button
            type="button"
            className={`sidebar-toggle${sidebarCollapsed ? ' sidebar-toggle--collapsed' : ''}`}
            onClick={toggleSidebar}
            aria-expanded={!sidebarCollapsed}
            aria-label={sidebarCollapsed ? 'Expandir navegación lateral' : 'Contraer navegación lateral'}
            title={sidebarCollapsed ? 'Expandir navegación lateral' : 'Contraer navegación lateral'}
          >
            <IconMenu />
          </button>
          <div className="app-topbar-heading">
            <span className="app-topbar-breadcrumb">{sectionLabel}</span>
          </div>
        </div>
        <button
          type="button"
          className="app-search"
          onClick={() => setPaletteOpen(true)}
          aria-label="Buscar pantalla, titular o cuenta"
          title="Buscar pantalla, titular o cuenta"
        >
          <span>Buscar pantalla, titular o cuenta...</span>
          <kbd className="app-kbd app-search-hint">{shortcutLabel}</kbd>
        </button>
        <div className="app-topbar-actions">
          <AlertBell />
          <button
            type="button"
            className="theme-toggle"
            onClick={toggleTheme}
            aria-pressed={theme === 'dark'}
            aria-label="Modo oscuro"
            title={`Cambiar a modo ${theme === 'light' ? 'oscuro' : 'claro'}`}
          >
            {theme === 'light' ? <IconMoon /> : <IconSun />}
          </button>
          <button type="button" className="logout-button" onClick={handleLogout} aria-label="Cerrar sesión">
            <IconSalir />
          </button>
        </div>
      </header>
      <CommandPalette open={paletteOpen} onClose={() => setPaletteOpen(false)} />
      {aiAvailable && !isIaPage && blockingOverlayCount === 0 ? (
        <div className="ai-floating-widget">
          <button
            type="button"
            ref={chatButtonRef}
            className={`ai-floating-button${chatOpen ? ' ai-floating-button--close' : ''}`}
            onClick={() => (chatOpen ? closeChat() : setChatOpen(true))}
            aria-expanded={chatOpen}
            aria-label={chatOpen ? 'Cerrar chat IA' : 'Abrir chat IA'}
            title={chatOpen ? 'Cerrar chat IA' : 'Abrir chat IA'}
          >
            {chatOpen ? <X size={24} strokeWidth={1.5} aria-hidden="true" /> : <IconAiFace state={aiLoading ? 'thinking' : 'idle'} size={48} />}
          </button>
          {chatOpen ? (
            <div className="ai-floating-chat" role="dialog" aria-modal="false" aria-label="Chat flotante IA">
              <Suspense fallback={null}>
                <AiChatPanel compact onClose={closeChat} />
              </Suspense>
            </div>
          ) : null}
        </div>
      ) : null}
    </>
  );
}
