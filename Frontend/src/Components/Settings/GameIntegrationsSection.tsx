import { useState } from 'react';
import { SlidersHorizontal } from 'lucide-react';
import { useSettings, useSettingsUpdater } from '../../Context/SettingsContext';
import { useAppState } from '../../Context/AppStateContext';
import {
  usePendingRecordingSettings,
  RECORDING_SETTING_GROUPS,
} from '../../Hooks/usePendingRecordingSettings';
import {
  GAME_INTEGRATIONS,
  GameIntegrationDef,
  requestOpenGameSettings,
} from '../../Utils/GameIntegrationRegistry';

// Logo files are named after the integration id
const LOGOS = import.meta.glob<string>('../../assets/game-logos/*.webp', {
  eager: true,
  import: 'default',
});

// Every logo gets the same area, so square ones aren't dwarfed by wide ones
const LOGO_AREA = 6400;
const LOGO_MAX_HEIGHT = 56;

const getLogoSize = (img: HTMLImageElement) => {
  const ratio = img.naturalWidth / img.naturalHeight;
  const height = Math.min(Math.sqrt(LOGO_AREA / ratio), LOGO_MAX_HEIGHT);
  return { width: height * ratio, height };
};

interface GameIntegrationCardProps {
  integration: GameIntegrationDef;
  enabled: boolean;
  showBackground: boolean;
  resolvedBackground?: string;
  onToggle: (enabled: boolean) => void;
  onConfigure?: () => void;
}

function GameIntegrationCard({
  integration,
  enabled,
  showBackground,
  resolvedBackground,
  onToggle,
  onConfigure,
}: GameIntegrationCardProps) {
  const logo = LOGOS[`../../assets/game-logos/${integration.id}.webp`];
  const [logoSize, setLogoSize] = useState<{ width: number; height: number }>();
  const bgImage = integration.backgroundImage ?? resolvedBackground;
  const hasSettings =
    (integration.options?.length ?? 0) > 0 || (integration.events?.length ?? 0) > 0;

  return (
    <label
      className={`group relative block bg-base-200 px-4 py-3 rounded-lg border cursor-pointer transition-colors ${enabled ? 'border-primary' : 'border-base-400'}`}
    >
      {/* Background image */}
      {showBackground && bgImage && (
        <div
          className="absolute inset-0 rounded-[inherit] bg-cover bg-center pointer-events-none"
          style={{
            backgroundImage: `url(${bgImage})`,
            opacity: (integration.coverOpacity ?? 35) / 100,
          }}
        />
      )}
      {integration.betaNote && (
        <span
          className="tooltip tooltip-bottom tooltip-primary absolute top-1.5 right-2.5 z-20 text-[10px] font-semibold text-primary drop-shadow-md [&::before]:delay-200 [&::after]:delay-200 [&::before]:text-left [&::before]:leading-snug [&::before]:max-w-52 [&::before]:[--tt-trans:calc(-100%+1rem)] [&::before]:px-3 [&::before]:py-2"
          data-tip={integration.betaNote}
        >
          Beta
        </span>
      )}
      {hasSettings && onConfigure && (
        <button
          type="button"
          title={`Configure ${integration.name} settings`}
          aria-label={`Configure ${integration.name} settings`}
          onClick={(e) => {
            e.preventDefault();
            e.stopPropagation();
            onConfigure();
          }}
          className="absolute bottom-1.5 right-1.5 z-20 p-1 rounded bg-base-300/80 hover:bg-base-300 text-base-content/75 hover:text-primary border border-base-400/70 transition-colors cursor-pointer"
        >
          <SlidersHorizontal size={13} />
        </button>
      )}
      <div className="relative z-10">
        <div className="flex items-center justify-center gap-2 h-14">
          {logo ? (
            <img
              src={logo}
              alt={integration.name}
              onLoad={(e) => setLogoSize(getLogoSize(e.currentTarget))}
              style={logoSize}
              className="h-10 min-w-0 max-w-full object-contain drop-shadow-md"
            />
          ) : (
            <h3 className="text-base font-semibold truncate">{integration.name}</h3>
          )}
          <input
            type="checkbox"
            className="sr-only"
            aria-label={integration.name}
            checked={enabled}
            onChange={(e) => onToggle(e.target.checked)}
          />
        </div>
        {integration.warningText && (
          <p className="text-xs text-warning mt-1">{integration.warningText}</p>
        )}
      </div>
    </label>
  );
}

export default function GameIntegrationsSection() {
  const settings = useSettings();
  const appState = useAppState();
  const updateSettings = useSettingsUpdater();
  const hasPendingChanges = usePendingRecordingSettings(RECORDING_SETTING_GROUPS.gameIntegrations);

  const handleToggle = (settingsKey: GameIntegrationDef['settingsKey'], enabled: boolean) => {
    updateSettings({
      gameIntegrations: {
        ...settings.gameIntegrations,
        [settingsKey]: {
          ...settings.gameIntegrations[settingsKey],
          enabled,
        },
      },
    });
  };

  return (
    <div className="p-4 bg-base-300 rounded-lg shadow-md border border-base-400">
      <div className="flex items-center gap-2 mb-2">
        <h2 className="text-xl font-semibold">Game Integrations</h2>
        {hasPendingChanges && (
          <span className="text-xs text-warning">(applies to next recording)</span>
        )}
      </div>
      <p className="text-sm opacity-70 mb-4">
        Enable automatic match and event detection for supported games. Click a game in{' '}
        <span className="font-medium text-base-content">Game Recording &amp; Overrides</span> above
        (or its settings button) to configure per-game events and integration options.
      </p>

      {/* Up to 4 per row, based on the section's own width rather than the window */}
      <div className="grid grid-cols-[repeat(auto-fill,minmax(max(13rem,calc((100%_-_2.25rem)/4)),1fr))] gap-3">
        {GAME_INTEGRATIONS.map((integration) => {
          const catalogCover = integration.igdbId
            ? appState.gameList.find((g) => g.igdbId === integration.igdbId)?.coverImageId
            : undefined;
          return (
            <GameIntegrationCard
              key={integration.id}
              integration={integration}
              enabled={settings.gameIntegrations[integration.settingsKey]?.enabled ?? true}
              showBackground={settings.showGameBackground && !settings.airplaneMode}
              resolvedBackground={
                catalogCover ? `https://segra.tv/api/games/cover/${catalogCover}` : undefined
              }
              onToggle={(enabled) => handleToggle(integration.settingsKey, enabled)}
              onConfigure={() =>
                requestOpenGameSettings({ name: integration.name, igdbId: integration.igdbId })
              }
            />
          );
        })}
      </div>
    </div>
  );
}
