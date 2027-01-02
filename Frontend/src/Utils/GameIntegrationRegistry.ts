import type { GameIntegrations } from '../Models/types';

export interface IntegrationOptionDef {
  key: string;
  label: string;
  description: string;
  defaultValue: boolean;
}

export interface IntegrationEventDef {
  key: string;
  label: string;
  description?: string;
  group?: string;
  defaultEnabled: boolean;
}

export interface GameIntegrationDef {
  id: string;
  name: string;
  igdbId?: number;
  settingsKey: keyof GameIntegrations;
  backgroundImage?: string;
  coverOpacity?: number;
  // Shows a Beta label, with this as its tooltip
  betaNote?: string;
  warningText?: string;
  options?: IntegrationOptionDef[];
  events?: IntegrationEventDef[];
}

export const GAME_INTEGRATIONS: GameIntegrationDef[] = [
  {
    id: 'apex-legends',
    name: 'Apex Legends',
    igdbId: 114795,
    settingsKey: 'apexLegends',
    betaNote: 'Tracks matches, knockdowns, eliminations, squad wipes, assists, deaths, and champion wins from the English HUD.',
    events: [
      { key: 'elimination', label: 'Eliminations', group: 'Combat', defaultEnabled: true },
      { key: 'knockdown', label: 'Knockdowns', group: 'Combat', defaultEnabled: true },
      { key: 'assist', label: 'Assists', group: 'Combat', defaultEnabled: true },
      { key: 'squadWipe', label: 'Squad Wipes', group: 'Combat', defaultEnabled: true },
      { key: 'death', label: 'Deaths', group: 'Combat', defaultEnabled: true },
      { key: 'champion', label: 'Champion Wins', group: 'Match', defaultEnabled: true },
    ],
  },
  {
    id: 'lol',
    name: 'League of Legends',
    igdbId: 115,
    settingsKey: 'leagueOfLegends',
    backgroundImage: 'https://segra.tv/api/games/cover/ar57ot',
  },
  {
    id: 'cs2',
    name: 'Counter-Strike 2',
    igdbId: 242408,
    settingsKey: 'counterStrike2',
    backgroundImage: 'https://segra.tv/api/games/cover/coaczd',
  },
  {
    id: 'fortnite',
    name: 'Fortnite',
    igdbId: 1905,
    settingsKey: 'fortnite',
    backgroundImage: 'https://segra.tv/api/games/cover/cocxbi',
  },
  {
    id: 'valorant',
    name: 'Valorant',
    igdbId: 126459,
    settingsKey: 'valorant',
    backgroundImage: 'https://segra.tv/api/games/cover/cocqbp',
  },
  {
    id: 'overwatch',
    name: 'Overwatch',
    igdbId: 125174,
    settingsKey: 'overwatch',
    backgroundImage: 'https://segra.tv/api/games/cover/cocqgt',
    betaNote: 'Kills and assists only work with color\u00a0blind mode off.',
  },
  {
    id: 'the-finals',
    name: 'THE FINALS',
    igdbId: 214417,
    settingsKey: 'theFinals',
    backgroundImage: 'https://segra.tv/api/games/cover/cod6ev',
  },
  {
    id: 'modern-warfare-4',
    name: 'Call of Duty: Modern Warfare 4',
    igdbId: 403310,
    settingsKey: 'modernWarfare4',
    backgroundImage: 'https://segra.tv/api/games/cover/coc4mu',
  },
  {
    id: 'gta',
    name: 'Grand Theft Auto',
    igdbId: 1020,
    settingsKey: 'gta',
    backgroundImage: 'https://segra.tv/api/games/cover/ar4pi5',
  },
  {
    id: 'peak',
    name: 'PEAK',
    igdbId: 349524,
    settingsKey: 'peak',
    backgroundImage: 'https://segra.tv/api/games/cover/cocokj',
    betaNote:
      'Splits each climb into its own session (skipping Airport lobby) and bookmarks summits, campfires, biomes, Scoutmaster spawns, revives, badges, and deaths.',
    options: [
      {
        key: 'keepAirportLobby',
        label: 'Keep Airport Lobby Footage',
        description:
          'Off by default — Airport and menu-only sessions are ignored and automatically discarded unless you add a manual bookmark.',
        defaultValue: false,
      },
    ],
    events: [
      { key: 'summit', label: 'PEAK Summit / Win', group: 'Run', defaultEnabled: true },
      { key: 'campfire', label: 'Campfire Checkpoints', group: 'Run', defaultEnabled: true },
      { key: 'biomeReached', label: 'Biomes Reached', group: 'Run', defaultEnabled: true },
      { key: 'scoutmaster', label: 'Scoutmaster Spawns', group: 'Moments', defaultEnabled: true },
      { key: 'badge', label: 'Badges Earned', group: 'Moments', defaultEnabled: true },
      { key: 'revive', label: 'Revives', group: 'Team', defaultEnabled: true },
      { key: 'death', label: 'Deaths', group: 'Team', defaultEnabled: true },
      { key: 'teammateDeath', label: 'Teammate Deaths', group: 'Team', defaultEnabled: true },
      { key: 'passOut', label: 'Pass Outs', group: 'Moments', defaultEnabled: true },
      { key: 'bigFall', label: 'Big Falls', group: 'Moments', defaultEnabled: true },
    ],
  },
  {
    id: 'pubg',
    name: 'PUBG: Battlegrounds',
    igdbId: 27789,
    settingsKey: 'pubg',
    backgroundImage: 'https://segra.tv/api/games/cover/sc87ll',
  },
  {
    id: 'rainbow-six-siege',
    name: 'Rainbow Six Siege',
    igdbId: 7360,
    settingsKey: 'rainbowSixSiege',
    backgroundImage: 'https://segra.tv/api/games/cover/ar6elp',
  },
  {
    id: 'battlefield-6',
    name: 'Battlefield 6',
    igdbId: 317407,
    settingsKey: 'battlefield6',
    backgroundImage: 'https://segra.tv/api/games/cover/coa5zt',
  },
  {
    id: 'rocket-league',
    name: 'Rocket League',
    igdbId: 11198,
    settingsKey: 'rocketLeague',
    backgroundImage: 'https://segra.tv/api/games/cover/ar5u6d',
    betaNote:
      'Uses Rocket League\u2019s official Stats API for per-match splitting and events. Restart Rocket League once after enabling.',
    options: [
      {
        key: 'recordFreeplayAndTraining',
        label: 'Keep Freeplay & Training Footage',
        description:
          'Off by default \u2014 Freeplay and Training sessions are ignored and automatically discarded unless you add a manual bookmark.',
        defaultValue: false,
      },
    ],
    events: [
      { key: 'goal', label: 'Goals', defaultEnabled: true },
      { key: 'overtimeGoal', label: 'Overtime Goals', defaultEnabled: true },
      { key: 'aerialGoal', label: 'Aerial Goals', defaultEnabled: true },
      { key: 'longGoal', label: 'Long Goals', defaultEnabled: true },
      { key: 'bicycleGoal', label: 'Bicycle Goals', defaultEnabled: true },
      { key: 'backwardsGoal', label: 'Backwards Goals', defaultEnabled: true },
      { key: 'turtleGoal', label: 'Turtle Goals', defaultEnabled: true },
      { key: 'poolShot', label: 'Pool Shots', defaultEnabled: true },
      { key: 'hatTrick', label: 'Hat Tricks', defaultEnabled: true },
      { key: 'save', label: 'Saves', defaultEnabled: true },
      { key: 'epicSave', label: 'Epic Saves', defaultEnabled: true },
      { key: 'savior', label: 'Savior (3 Saves)', defaultEnabled: true },
      { key: 'assist', label: 'Assists', defaultEnabled: true },
      { key: 'playmaker', label: 'Playmaker (3 Assists)', defaultEnabled: true },
      { key: 'demolition', label: 'Demolitions', defaultEnabled: true },
      { key: 'extermination', label: 'Extermination', defaultEnabled: true },
      { key: 'demolished', label: 'Demolished', defaultEnabled: true },
      { key: 'mvp', label: 'MVP', defaultEnabled: true },
    ],
  },
  {
    id: 'rust',
    name: 'Rust',
    igdbId: 3277,
    settingsKey: 'rust',
    backgroundImage: 'https://segra.tv/api/games/cover/coajjj',
    coverOpacity: 55,
  },
  {
    id: 'wardogs',
    name: 'WARDOGS',
    igdbId: 388285,
    settingsKey: 'wardogs',
    backgroundImage: 'https://segra.tv/api/games/cover/cocs6d',
  },
  {
    id: 'minecraft',
    name: 'Minecraft',
    igdbId: 135400,
    settingsKey: 'minecraft',
    backgroundImage: 'https://segra.tv/api/games/cover/co8fu7',
  },
  {
    id: 'deadlock',
    name: 'Deadlock',
    igdbId: 301298,
    settingsKey: 'deadlock',
    backgroundImage: 'https://segra.tv/api/games/cover/scuhl8',
  },
  {
    id: 'dota2',
    name: 'Dota 2',
    igdbId: 2963,
    settingsKey: 'dota2',
    backgroundImage: 'https://segra.tv/api/games/cover/q6dxlfgq7e01ktv2zejz',
  },
  {
    id: 'war-thunder',
    name: 'War Thunder',
    igdbId: 2165,
    settingsKey: 'warThunder',
    backgroundImage: 'https://segra.tv/api/games/cover/co1p78',
  },
  {
    id: 'runescape-dragonwilds',
    name: 'RuneScape: Dragonwilds',
    igdbId: 337712,
    settingsKey: 'runescapeDragonwilds',
    backgroundImage: 'https://segra.tv/api/games/cover/ar3en0',
  },
];

GAME_INTEGRATIONS.sort((a, b) => a.name.localeCompare(b.name));

export function findGameIntegration(
  igdbId?: number | null,
  name?: string,
): GameIntegrationDef | undefined {
  if (igdbId != null) {
    const byId = GAME_INTEGRATIONS.find((i) => i.igdbId === igdbId);
    if (byId) return byId;
  }
  if (name) {
    const lower = name.toLowerCase();
    return GAME_INTEGRATIONS.find((i) => i.name.toLowerCase() === lower);
  }
  return undefined;
}

export const OPEN_GAME_SETTINGS_EVENT = 'segra:open-game-settings';

export interface OpenGameSettingsDetail {
  name: string;
  igdbId?: number;
}

export function requestOpenGameSettings(detail: OpenGameSettingsDetail) {
  window.dispatchEvent(new CustomEvent<OpenGameSettingsDetail>(OPEN_GAME_SETTINGS_EVENT, { detail }));
}
