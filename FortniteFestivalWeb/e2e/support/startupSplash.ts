import type { Page } from '@playwright/test';

type SplashProbeWindow = Window & {
  __startupSplashNodes?: Element[];
  __startupSpinnerNodes?: Element[];
  __startupRevealSnapshot?: StartupRevealSnapshot | null;
};

export type StartupSplashNodeCounts = {
  splashes: number;
  spinners: number;
  currentIsFirst: boolean;
};

export type StartupRevealSnapshot = {
  splashPhase: string | null;
  splashPointerEvents: string;
  shellPhase: string | null;
  shellOpacity: string;
  shellInert: boolean;
  shellAriaHidden: string | null;
  nodes: StartupSplashNodeCounts;
};

/**
 * Records every startup splash and splash spinner element inserted from the
 * first document mutation, so specs can prove bootstrap stages reuse one node
 * instead of remounting it (a remount restarts the spinner animation).
 */
export async function recordStartupSplashNodes(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const state = window as SplashProbeWindow;
    const splashes: Element[] = [];
    const spinners: Element[] = [];
    state.__startupSplashNodes = splashes;
    state.__startupSpinnerNodes = spinners;
    const remember = (list: Element[], element: Element) => {
      if (!list.includes(element)) list.push(element);
    };
    const collect = (root: Element, selector: string) => [
      ...(root.matches(selector) ? [root] : []),
      ...root.querySelectorAll(selector),
    ];
    new MutationObserver(records => {
      for (const record of records) {
        for (const node of record.addedNodes) {
          if (!(node instanceof Element)) continue;
          for (const splash of collect(node, '[data-testid="startup-splash"]')) remember(splashes, splash);
          for (const spinner of collect(node, '[data-testid="arc-spinner"]')) {
            if (spinner.closest('[data-testid="startup-splash"]')) remember(spinners, spinner);
          }
        }
      }
    }).observe(document, { childList: true, subtree: true });
  });
}

export async function readStartupSplashNodes(page: Page): Promise<StartupSplashNodeCounts> {
  return page.evaluate(() => {
    const state = window as SplashProbeWindow;
    const splashes = state.__startupSplashNodes ?? [];
    const current = document.querySelector('[data-testid="startup-splash"]');
    return {
      splashes: splashes.length,
      spinners: state.__startupSpinnerNodes?.length ?? 0,
      currentIsFirst: current !== null && current === splashes[0],
    };
  });
}

/**
 * Captures the transient `data-phase="revealing"` commit synchronously in-page
 * so assertions do not race Playwright IPC round-trips against the 300ms fade
 * and unmount window.
 */
export async function observeStartupReveal(page: Page): Promise<void> {
  await page.evaluate(() => {
    const state = window as SplashProbeWindow;
    state.__startupRevealSnapshot = null;

    const capture = (splash: Element) => {
      const shell = document.querySelector('[data-testid="app-shell"]');
      const splashes = state.__startupSplashNodes ?? [];
      state.__startupRevealSnapshot = {
        splashPhase: splash.getAttribute('data-phase'),
        splashPointerEvents: getComputedStyle(splash).pointerEvents,
        shellPhase: shell?.getAttribute('data-startup-phase') ?? null,
        shellOpacity: shell ? getComputedStyle(shell).opacity : '',
        shellInert: shell?.hasAttribute('inert') ?? false,
        shellAriaHidden: shell?.getAttribute('aria-hidden') ?? null,
        nodes: {
          splashes: splashes.length,
          spinners: state.__startupSpinnerNodes?.length ?? 0,
          currentIsFirst: splash.isConnected && splash === splashes[0],
        },
      };
    };

    const existing = document.querySelector('[data-testid="startup-splash"][data-phase="revealing"]');
    if (existing) {
      capture(existing);
      return;
    }

    const observer = new MutationObserver(() => {
      const revealing = document.querySelector('[data-testid="startup-splash"][data-phase="revealing"]');
      if (!revealing) return;
      observer.disconnect();
      capture(revealing);
    });
    observer.observe(document, {
      childList: true,
      subtree: true,
      attributes: true,
      attributeFilter: ['data-phase'],
    });
  });
}

export async function readStartupReveal(page: Page): Promise<StartupRevealSnapshot | null> {
  return page.evaluate(() => (
    (window as SplashProbeWindow).__startupRevealSnapshot ?? null
  ));
}
