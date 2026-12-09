import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import '@mantine/core/styles.css';
import './chart.css';
import { userManager, startIdleTimer } from './auth';
import { App } from './App';

const queryClient = new QueryClient({ defaultOptions: { queries: { retry: 1, refetchOnWindowFocus: false } } });

async function boot() {
  if (window.location.pathname === '/callback') {
    const user = await userManager.signinRedirectCallback();
    window.history.replaceState({}, '', typeof user.state === 'string' ? user.state : '/');
  }
  startIdleTimer();
  createRoot(document.getElementById('root')!).render(
    <StrictMode>
      <MantineProvider>
        <QueryClientProvider client={queryClient}>
          <App />
        </QueryClientProvider>
      </MantineProvider>
    </StrictMode>,
  );
}

void boot();
