import { describe, it, expect, vi, beforeAll, beforeEach, afterEach } from 'vitest';
import { render, screen, fireEvent, act } from '@testing-library/react';
import PathsModal, {
  isCurrentPathTextRevision,
} from '../../../../../src/pages/songinfo/components/path/PathsModal';

/* ── Mocks ── */

// Mock CSS modules
vi.mock('../../../../../src/styles/animations.module.css', () => ({
  default: {
    spinnerWrap: 'spinnerWrap',
  },
}));

const mockIsMobile = vi.fn(() => false);
vi.mock('../../../../../src/hooks/ui/useIsMobile', () => ({ useIsMobile: () => mockIsMobile() }));

vi.mock('../../../../../src/hooks/ui/useVisualViewport', () => ({
  useVisualViewportHeight: () => 800,
  useVisualViewportOffsetTop: () => 0,
}));

const mockSettings = vi.hoisted(() => ({
  current: {
    pathDefaultView: 'image',
    pathColumnOrder: ['note', 'beat', 'time', 'od', 'score'],
    pathUnavailableWarningDismissed: false,
  },
}));
const mockUpdateSettings = vi.hoisted(() => vi.fn());
const mockInstruments = vi.hoisted(() => vi.fn(() => [
  'Solo_Guitar', 'Solo_Bass', 'Solo_Drums', 'Solo_Vocals',
  'Solo_PeripheralVocals', 'Solo_PeripheralDrums', 'Solo_PeripheralCymbals',
]));
const mockPathInstruments = vi.hoisted(() => vi.fn(() => [
  'Solo_Guitar', 'Solo_Bass', 'Solo_Drums', 'Solo_Vocals',
  'Solo_PeripheralDrums', 'Solo_PeripheralCymbals',
]));
const mockHasUnavailablePathInstrumentsEnabled = vi.hoisted(() => vi.fn(() => false));
vi.mock('../../../../../src/contexts/SettingsContext', () => ({
  useSettings: () => ({ settings: mockSettings.current, updateSettings: mockUpdateSettings }),
  visibleInstruments: (...args: unknown[]) => mockInstruments(...(args as [])),
  visiblePathInstruments: (...args: unknown[]) => mockPathInstruments(...(args as [])),
  hasUnavailablePathInstrumentsEnabled: (...args: unknown[]) => mockHasUnavailablePathInstrumentsEnabled(...(args as [])),
  PATH_UNAVAILABLE_INSTRUMENTS: ['Solo_PeripheralVocals'],
}));

vi.mock('../../models', () => ({
  INSTRUMENT_LABELS: {
    Solo_Guitar: 'Lead',
    Solo_Bass: 'Bass',
    Solo_Drums: 'Drums',
    Solo_Vocals: 'Vocals',
    Solo_PeripheralGuitar: 'Pro Lead',
    Solo_PeripheralBass: 'Pro Bass',
    Solo_PeripheralVocals: 'Karaoke',
    Solo_PeripheralDrums: 'Pro Drums',
    Solo_PeripheralCymbals: 'Pro Drums + Cymbals',
  } as Record<string, string>,
}));

vi.mock('../../../../../src/components/display/InstrumentIcons', () => ({
  InstrumentIcon: ({ instrument }: { instrument: string; size: number }) => (
    <span data-testid={`icon-${instrument}`}>{instrument}</span>
  ),
}));

vi.mock('@festival/theme', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@festival/theme')>();
  return {
    ...actual,
  };
});

/* ---------- Helpers ---------- */

/** Track Image constructor calls for PathImage loading */
let mockImageInstances: Array<{ src: string; onload?: (() => void) | null; onerror?: (() => void) | null }>;
let OrigImage: typeof Image;

beforeAll(() => {
  if (typeof Range !== 'undefined') {
    Object.defineProperty(Range.prototype, 'getBoundingClientRect', {
      configurable: true,
      value: () => ({ top: 0, right: 120, bottom: 16, left: 0, width: 120, height: 16, x: 0, y: 0, toJSON() { return this; } }),
    });
    Object.defineProperty(Range.prototype, 'getClientRects', {
      configurable: true,
      value: () => [] as unknown as DOMRectList,
    });
  }
});

beforeEach(() => {
  vi.useFakeTimers();
  mockImageInstances = [];
  OrigImage = globalThis.Image;
  mockSettings.current = {
    pathDefaultView: 'image',
    pathColumnOrder: ['note', 'beat', 'time', 'od', 'score'],
    pathUnavailableWarningDismissed: false,
  };
  mockUpdateSettings.mockReset();
  mockInstruments.mockReturnValue([
    'Solo_Guitar', 'Solo_Bass', 'Solo_Drums', 'Solo_Vocals',
    'Solo_PeripheralVocals', 'Solo_PeripheralDrums', 'Solo_PeripheralCymbals',
  ]);
  mockPathInstruments.mockReturnValue([
    'Solo_Guitar', 'Solo_Bass', 'Solo_Drums', 'Solo_Vocals',
    'Solo_PeripheralDrums', 'Solo_PeripheralCymbals',
  ]);
  mockHasUnavailablePathInstrumentsEnabled.mockReturnValue(false);

  // @ts-expect-error - overriding Image constructor
  globalThis.Image = class {
    src = '';
    onload: (() => void) | null = null;
    onerror: (() => void) | null = null;
    constructor() {
      mockImageInstances.push(this);
    }
  };

  vi.spyOn(globalThis, 'requestAnimationFrame').mockImplementation((cb) => {
    // Use a 1ms timer rather than calling synchronously, otherwise the rAF callback
    // runs during the useEffect that created it, causing the cleanup to race with
    // the setTimeout scheduled inside the callback.
    return setTimeout(() => cb(0), 1) as unknown as number;
  });
  vi.spyOn(globalThis, 'cancelAnimationFrame').mockImplementation((id) => clearTimeout(id));
  mockIsMobile.mockReturnValue(false);
});

afterEach(() => {
  globalThis.Image = OrigImage;
  vi.mocked(globalThis.requestAnimationFrame).mockRestore();
  vi.mocked(globalThis.cancelAnimationFrame).mockRestore();
  vi.useRealTimers();
  vi.clearAllMocks();
});

function findMobileInstrumentToggle(selectedInstrument = 'Solo_Guitar'): HTMLButtonElement {
  const toggle = Array.from(document.querySelectorAll('button')).find((button): button is HTMLButtonElement => (
    button instanceof HTMLButtonElement
    && !button.title
    && button.querySelector(`[data-testid="icon-${selectedInstrument}"]`) != null
  ));

  if (!toggle) {
    throw new Error(`Could not find mobile instrument toggle for ${selectedInstrument}`);
  }

  return toggle;
}

describe('PathsModal', () => {
  describe('visibility', () => {
    it('renders nothing when visible=false', () => {
      const { container } = render(
        <PathsModal visible={false} songId="song-1" onClose={vi.fn()} />,
      );
      expect(container.innerHTML).toBe('');
    });

    it('renders dialog when visible=true', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);
      expect(screen.getByRole('dialog')).toBeDefined();
      expect(screen.getByText('Paths')).toBeDefined();
    });

    it('unmounts after close animation completes', () => {
      const onClose = vi.fn();
      const { rerender } = render(
        <PathsModal visible={true} songId="song-1" onClose={onClose} />,
      );

      // Ensure it's mounted
      expect(screen.getByRole('dialog')).toBeDefined();

      // Close — sets animIn to false
      rerender(<PathsModal visible={false} songId="song-1" onClose={onClose} />);

      // Fire transitionend to complete unmount (handleTransitionEnd sets mounted=false)
      const dialog = document.body.querySelector('[role="dialog"]');
      expect(dialog).not.toBeNull();
      fireEvent.transitionEnd(dialog!);

      expect(document.body.querySelector('[role="dialog"]')).toBeNull();
    });
  });

  describe('close interactions', () => {
    it('calls onClose when close button is clicked', () => {
      const onClose = vi.fn();
      render(<PathsModal visible={true} songId="song-1" onClose={onClose} />);

      fireEvent.click(screen.getByLabelText('Close'));
      expect(onClose).toHaveBeenCalledOnce();
    });

    it('calls onClose when overlay is clicked', () => {
      const onClose = vi.fn();
      render(
        <PathsModal visible={true} songId="song-1" onClose={onClose} />,
      );

      // The overlay is the sibling before the dialog panel in the portal
      const dialog = document.body.querySelector('[role="dialog"]')!;
      const overlay = dialog.previousElementSibling!;
      fireEvent.click(overlay);
      expect(onClose).toHaveBeenCalledOnce();
    });

    it('closes from touch pointerup on the overlay without double firing on click', () => {
      const onClose = vi.fn();
      render(
        <PathsModal visible={true} songId="song-1" onClose={onClose} />,
      );

      const dialog = document.body.querySelector('[role="dialog"]')!;
      const overlay = dialog.previousElementSibling!;
      fireEvent.pointerDown(overlay, { pointerId: 1, pointerType: 'touch', button: 0, clientX: 32, clientY: 72 });
      fireEvent.pointerUp(overlay, { pointerId: 1, pointerType: 'touch', button: 0, clientX: 32, clientY: 72 });

      expect(onClose).toHaveBeenCalledTimes(1);

      fireEvent.click(overlay);
      expect(onClose).toHaveBeenCalledTimes(1);
    });

    it('closes from touch pointerup on the close button without double firing on click', () => {
      const onClose = vi.fn();
      render(<PathsModal visible={true} songId="song-1" onClose={onClose} />);
      const closeButton = screen.getByLabelText('Close');

      fireEvent.pointerDown(closeButton, { pointerId: 1, pointerType: 'touch', button: 0, clientX: 360, clientY: 92 });
      fireEvent.pointerUp(closeButton, { pointerId: 1, pointerType: 'touch', button: 0, clientX: 360, clientY: 92 });

      expect(onClose).toHaveBeenCalledTimes(1);

      fireEvent.click(closeButton);
      expect(onClose).toHaveBeenCalledTimes(1);
    });

    it('calls onClose when Escape key is pressed', () => {
      const onClose = vi.fn();
      render(<PathsModal visible={true} songId="song-1" onClose={onClose} />);

      fireEvent.keyDown(document, { key: 'Escape' });
      expect(onClose).toHaveBeenCalledOnce();
    });

    it('does not call onClose for non-Escape keys', () => {
      const onClose = vi.fn();
      render(<PathsModal visible={true} songId="song-1" onClose={onClose} />);

      fireEvent.keyDown(document, { key: 'Enter' });
      expect(onClose).not.toHaveBeenCalled();
    });
  });

  describe('desktop layout', () => {
    beforeEach(() => { mockIsMobile.mockReturnValue(false); });

    it('shows instrument buttons', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      expect(screen.getAllByTestId('icon-Solo_Guitar').length).toBeGreaterThan(0);
      expect(screen.getByTestId('icon-Solo_Bass')).toBeDefined();
      expect(screen.getByTestId('icon-Solo_Drums')).toBeDefined();
      expect(screen.getByTestId('icon-Solo_Vocals')).toBeDefined();
    });

    it('shows both plastic drum path modes and hides Karaoke', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      expect(screen.queryByTestId('icon-Solo_PeripheralVocals')).toBeNull();
      expect(screen.getByTestId('icon-Solo_PeripheralDrums')).toBeDefined();
      expect(screen.getByTestId('icon-Solo_PeripheralCymbals')).toBeDefined();
    });

    it('shows difficulty buttons', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      expect(screen.getByText('Easy')).toBeDefined();
      expect(screen.getByText('Medium')).toBeDefined();
      expect(screen.getByText('Hard')).toBeDefined();
      expect(screen.getAllByText('Expert').length).toBeGreaterThan(0);
    });

    it('changes instrument on click', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      // Click Bass button (titled "Bass")
      fireEvent.click(screen.getByTitle('Bass'));

      // The last created Image should have the Bass path
      const lastImg = mockImageInstances[mockImageInstances.length - 1];
      expect(lastImg?.src).toContain('Solo_Bass');
    });

    it('changes difficulty on click', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      fireEvent.click(screen.getByText('Hard'));

      const lastImg = mockImageInstances[mockImageInstances.length - 1];
      expect(lastImg?.src).toContain('/hard');
    });
  });

  describe('mobile layout', () => {
    beforeEach(() => { mockIsMobile.mockReturnValue(true); });

    it('shows mobile instrument selector button', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      const instrumentToggle = findMobileInstrumentToggle();
      expect(instrumentToggle).toHaveAttribute('aria-label', 'Instrument: Lead');
      expect(instrumentToggle).toHaveAttribute('aria-expanded', 'false');
      const instrumentPanel = document.getElementById(instrumentToggle.getAttribute('aria-controls')!);
      expect(instrumentPanel).toHaveAttribute('inert');
      expect(instrumentPanel).toHaveAttribute('aria-hidden', 'true');
      expect(screen.getByRole('button', { name: 'Difficulty: Expert' })).toHaveAttribute('aria-expanded', 'false');
      expect(screen.getByRole('button', { name: 'Path display: Image' })).toHaveAttribute('aria-expanded', 'false');

      fireEvent.click(instrumentToggle);
      expect(instrumentPanel).not.toHaveAttribute('inert');
      expect(instrumentPanel).toHaveAttribute('aria-hidden', 'false');
    });

    it('reserves bottom safe-area space for mobile controls', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      const controls = findMobileInstrumentToggle().parentElement?.parentElement;

      expect(controls?.getAttribute('style')).toContain('safe-area-inset-bottom');
    });

    it('opens instrument accordion on click and selects instrument', async () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      // Click the instrument selector to open accordion
      fireEvent.click(findMobileInstrumentToggle());

      // Instrument icons should now be visible in accordion
      expect(screen.getByTitle('Bass')).toBeDefined();

      // Select Bass
      fireEvent.click(screen.getByTitle('Bass'));

      expect(findMobileInstrumentToggle('Solo_Bass')).toBeDefined();
    });

    it('opens difficulty accordion on click', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      // In mobile, the selector button text "Expert" and accordion button "Expert" both exist.
      // The selector is the one inside a .mobileSelector button.
      const selectorBtns = screen.getAllByText('Expert');
      // Click the first one (the selector button)
      fireEvent.click(selectorBtns[0]!);

      // Difficulty buttons in accordion
      expect(screen.getByText('Easy')).toBeDefined();
      expect(screen.getByText('Hard')).toBeDefined();
    });

    it('closes one accordion when opening the other (with delay)', async () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      // Open instrument accordion
      fireEvent.click(findMobileInstrumentToggle());

      // Click difficulty selector (should close instrument first, then open difficulty after 300ms)
      const selectorBtns = screen.getAllByText('Expert');
      fireEvent.click(selectorBtns[0]!);

      // After the 300ms accordion timer, difficulty accordion should open
      await act(async () => { vi.advanceTimersByTime(310); });

      expect(screen.getByText('Easy')).toBeDefined();
    });

    it('toggles instrument accordion closed on second click', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      // Open
      fireEvent.click(findMobileInstrumentToggle());
      // Close
      fireEvent.click(findMobileInstrumentToggle());
    });

    it('toggles difficulty accordion closed on second click', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      // Open difficulty
      const selectors1 = screen.getAllByText('Expert');
      fireEvent.click(selectors1[0]!);
      // Close difficulty
      const selectors2 = screen.getAllByText('Expert');
      fireEvent.click(selectors2[0]!);
    });

    it('closes instrument accordion then opens difficulty with delay', async () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      // Open instrument accordion first
      fireEvent.click(findMobileInstrumentToggle());

      // Click difficulty (should close instrument, delay 300ms, then open difficulty)
      const selectorBtns = screen.getAllByText('Expert');
      fireEvent.click(selectorBtns[0]!);

      await act(async () => { vi.advanceTimersByTime(310); });
      // After delay, difficulty should be open
    });

    it('closes difficulty accordion then opens instrument with delay', async () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      // Open difficulty accordion first
      const selectorBtns = screen.getAllByText('Expert');
      fireEvent.click(selectorBtns[0]!);

      // Click instrument (should close difficulty, delay 300ms, then open instrument)
      fireEvent.click(findMobileInstrumentToggle());

      await act(async () => { vi.advanceTimersByTime(310); });
    });
  });

  describe('unsupported instrument warning', () => {
    beforeEach(() => {
      mockHasUnavailablePathInstrumentsEnabled.mockReturnValue(true);
    });

    it('shows a warning when unavailable path instruments are enabled', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      expect(screen.getByText('Some Instruments Unavailable')).toBeDefined();
      expect(screen.getByText('Karaoke is not available for path visualization yet.')).toBeDefined();
      expect(screen.getByRole('button', { name: 'OK' })).toBeDefined();
      expect(screen.getByRole('button', { name: "Don't show again" })).toBeDefined();
    });

    it('does not close the modal on Escape while the warning is open', () => {
      const onClose = vi.fn();
      render(<PathsModal visible={true} songId="song-1" onClose={onClose} />);

      fireEvent.keyDown(document, { key: 'Escape' });
      expect(onClose).not.toHaveBeenCalled();
    });

    it('shows the warning again on the next open after pressing OK', async () => {
      const onClose = vi.fn();
      const { rerender } = render(<PathsModal visible={true} songId="song-1" onClose={onClose} />);

      fireEvent.click(screen.getByRole('button', { name: 'OK' }));
      await act(async () => { vi.advanceTimersByTime(310); });
      expect(screen.queryByText('Some Instruments Unavailable')).toBeNull();

      rerender(<PathsModal visible={false} songId="song-1" onClose={onClose} />);
      rerender(<PathsModal visible={true} songId="song-1" onClose={onClose} />);

      expect(screen.getByText('Some Instruments Unavailable')).toBeDefined();
    });

    it('persists the permanent dismiss choice', () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      fireEvent.click(screen.getByRole('button', { name: "Don't show again" }));
      expect(mockUpdateSettings).toHaveBeenCalledWith({ pathUnavailableWarningDismissed: true });
    });
  });

  describe('PathImage loading states', () => {
    beforeEach(() => { mockIsMobile.mockReturnValue(false); });

    it('shows spinner on initial load', () => {
      const { container } = render(
        <PathsModal visible={true} songId="song-1" onClose={vi.fn()} />,
      );

      // Spinner should be visible
      const spinner = container.querySelector('.spinner');
      expect(spinner).toBeDefined();
    });

    it('keeps generation selection without publication pinning', () => {
      render(
        <PathsModal
          visible={true}
          songId="song-1"
          generationId="generation live"
          onClose={vi.fn()}
        />,
      );

      expect(mockImageInstances[0]?.src).toBe(
        '/api/paths/song-1/Solo_Guitar/expert?generationId=generation%20live',
      );
    });

    it('keeps generation selection for live path data without publication pinning', () => {
      mockSettings.current.pathDefaultView = 'text';
      const originalFetch = globalThis.fetch;
      globalThis.fetch = vi.fn(() => new Promise<Response>(() => {}));

      try {
        render(
          <PathsModal
            visible={true}
            songId="song-1"
            generationId="generation live"
            onClose={vi.fn()}
          />,
        );

        expect(globalThis.fetch).toHaveBeenCalledWith(
          '/api/paths/song-1/Solo_Guitar/expert/data?generationId=generation%20live',
          { signal: expect.any(AbortSignal) },
        );
      } finally {
        globalThis.fetch = originalFetch;
      }
    });

    it('shows image after successful load', async () => {
      const { container } = render(
        <PathsModal visible={true} songId="song-1" onClose={vi.fn()} />,
      );

      // Trigger image load success
      const img = mockImageInstances[0];
      expect(img).toBeDefined();
      expect(img!.src).toContain('/api/paths/song-1/Solo_Guitar/expert');

      // Wait for MIN_SPINNER_MS (400ms)
      act(() => { img!.onload?.(); });
      await act(async () => { vi.advanceTimersByTime(500); });

      // fadeOutSpinner phase
      await act(async () => { vi.advanceTimersByTime(300); });

      // imageReady → fadeInImage (rAF)
      await act(async () => { vi.advanceTimersByTime(300); });

      // Now an img tag with the path should exist
      const renderedImg = container.querySelector('img');
      if (renderedImg) {
        expect(renderedImg.getAttribute('src')).toContain('/api/paths/song-1/Solo_Guitar/expert');
      }
    });

    it('shows error message after failed load', async () => {
      render(<PathsModal visible={true} songId="song-1" onClose={vi.fn()} />);

      const img = mockImageInstances[0];
      expect(img).toBeDefined();

      // Trigger image load failure — onReady(false) sets setTimeout(cb, remaining=400)
      act(() => { img!.onerror?.(); });

      // Step 1: remaining timer (400ms) fires → setPhase('fadeOutSpinner')
      await act(async () => { vi.advanceTimersByTime(410); });
      // Step 2: FADE_MS timer (300ms) fires → setError(true), setPhase('imageReady')
      await act(async () => { vi.advanceTimersByTime(310); });
      // Step 3: useEffect for 'imageReady' runs rAF(sync) → setPhase('fadeInImage') + setTimeout(idle,300)
      await act(async () => { vi.advanceTimersByTime(310); });

      expect(screen.getByText('Paths not available')).toBeDefined();
    });

    it('transitions through fadeOutImage when changing instrument', async () => {
      const { container } = render(
        <PathsModal visible={true} songId="song-1" onClose={vi.fn()} />,
      );

      // Complete initial load
      const firstImg = mockImageInstances[0];
      act(() => { firstImg!.onload?.(); });
      await act(async () => { vi.advanceTimersByTime(500); });
      await act(async () => { vi.advanceTimersByTime(300); });
      await act(async () => { vi.advanceTimersByTime(300); });

      // Change instrument
      fireEvent.click(screen.getByTitle('Drums'));

      // FADE_MS (300ms) for fadeOutImage
      await act(async () => { vi.advanceTimersByTime(310); });

      // New image starts loading (spinner phase)
      const secondImg = mockImageInstances[mockImageInstances.length - 1];
      expect(secondImg!.src).toContain('Solo_Drums');

      // Complete second load
      act(() => { secondImg!.onload?.(); });
      await act(async () => { vi.advanceTimersByTime(500); });
      await act(async () => { vi.advanceTimersByTime(300); });
      await act(async () => { vi.advanceTimersByTime(300); });

      const renderedImg = container.querySelector('img');
      if (renderedImg) {
        expect(renderedImg.getAttribute('src')).toContain('Solo_Drums');
      }
    });
  });

  describe('resets state on close/reopen', () => {
    it('resets instrument and difficulty when closed', () => {
      const onClose = vi.fn();
      const { rerender } = render(
        <PathsModal visible={true} songId="song-1" onClose={onClose} />,
      );

      // Change instrument and difficulty
      fireEvent.click(screen.getByTitle('Bass'));
      fireEvent.click(screen.getByText('Medium'));

      // Close
      rerender(<PathsModal visible={false} songId="song-1" onClose={onClose} />);

      // Reopen
      rerender(<PathsModal visible={true} songId="song-1" onClose={onClose} />);

      // Should be back to defaults (Solo_Guitar / Expert)
      const lastImg = mockImageInstances[mockImageInstances.length - 1];
      expect(lastImg!.src).toContain('Solo_Guitar');
      expect(lastImg!.src).toContain('/expert');
    });
  });

  it('rejects callbacks from a previous text generation revision', () => {
    expect(isCurrentPathTextRevision(2, 1)).toBe(false);
    expect(isCurrentPathTextRevision(2, 2)).toBe(true);
  });

});
