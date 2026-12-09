import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { MantineProvider, createTheme, localStorageColorSchemeManager } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import '@fontsource-variable/plus-jakarta-sans';
import '@mantine/core/styles.css';
import './tokens.css';
import './chart.css';
import { userManager, startIdleTimer } from './auth';
import { App } from './App';

// Devisafe Everywhere brand (docs/brand/tokens.css): teal-800 is the action colour (white text 5.7:1); 500 is for the logo only.
const theme = createTheme({
  primaryColor: 'ds',
  primaryShade: { light: 8, dark: 6 },
  colors: {
    ds: ['#e3f6f8', '#c4ecf0', '#9fdfe6', '#6fcfd8', '#3cc0cc', '#00b3c2', '#00a2b0', '#08919c', '#00727c', '#005a62'],
  },
  fontFamily: 'var(--ds-font)',
  fontFamilyMonospace: 'var(--ds-font-mono)',
  headings: { fontFamily: 'var(--ds-font)', fontWeight: '700' },
  defaultRadius: 'md',
  cursorType: 'pointer',
  components: {
    Paper: { defaultProps: { radius: 'lg', withBorder: true }, styles: { root: { boxShadow: 'var(--ds-card-shadow)' } } },
    Card: { defaultProps: { radius: 'lg', withBorder: true } },
    Badge: { defaultProps: { radius: 'sm', variant: 'light' }, styles: { root: { textTransform: 'none', fontWeight: 600 } } },
    Button: { styles: { root: { fontWeight: 600 } } },
    Table: { defaultProps: { verticalSpacing: 'sm', horizontalSpacing: 'md' } },
    Modal: { defaultProps: { radius: 'lg', centered: true, overlayProps: { blur: 2 } } },
    Tabs: { styles: { tab: { fontWeight: 600 } } },
  },
});

const queryClient = new QueryClient({ defaultOptions: { queries: { retry: 1, refetchOnWindowFocus: false } } });

async function boot() {
  if (window.location.pathname === '/callback') {
    const user = await userManager.signinRedirectCallback();
    window.history.replaceState({}, '', typeof user.state === 'string' ? user.state : '/');
  }
  startIdleTimer();
  createRoot(document.getElementById('root')!).render(
    <StrictMode>
      <MantineProvider theme={theme} defaultColorScheme="light" colorSchemeManager={localStorageColorSchemeManager({ key: 'ds-color-scheme' })}>
        <QueryClientProvider client={queryClient}>
          <App />
        </QueryClientProvider>
      </MantineProvider>
    </StrictMode>,
  );
}

void boot();
