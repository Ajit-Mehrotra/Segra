import { BookmarkType, Content } from '../Models/types';

const DAY_MS = 24 * 60 * 60 * 1000;

// Until 05:00 the night still counts as the evening before; after that, days follow the calendar
const NIGHT_END_HOUR = 5;

// The day a moment belongs to, as local midnight, when days start at startHour. Built from
// wall-clock fields so the night the clocks change still splits at that hour.
const startOfDay = (d: Date, startHour: number) => {
  const day = new Date(d.getFullYear(), d.getMonth(), d.getDate(), d.getHours() - startHour);
  return new Date(day.getFullYear(), day.getMonth(), day.getDate());
};

// Whole days between the date and today; 0 is today
const daysAgo = (date: Date, now: Date) => {
  const startHour = now.getHours() < NIGHT_END_HOUR ? NIGHT_END_HOUR : 0;
  return Math.round(
    (startOfDay(now, startHour).getTime() - startOfDay(date, startHour).getTime()) / DAY_MS,
  );
};

// timeStyle keeps each locale's own form: 00:19 in 24-hour locales, 12:19 AM in en-US
export const timeFormat = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' });
const shortWeekdayFormat = new Intl.DateTimeFormat(undefined, { weekday: 'short' });
const dayMonthFormat = new Intl.DateTimeFormat(undefined, { day: 'numeric', month: 'short' });
const dayMonthYearFormat = new Intl.DateTimeFormat(undefined, {
  day: 'numeric',
  month: 'short',
  year: 'numeric',
});

// "Yesterday, 22:55", "Sat, 21:04" or "14 Nov"
export function formatCreatedAt(createdAt: string, now = new Date()): string {
  const date = new Date(createdAt);
  if (isNaN(date.getTime())) return '';
  const time = timeFormat.format(date);
  const days = daysAgo(date, now);
  if (days <= 0) return `Today, ${time}`;
  if (days === 1) return `Yesterday, ${time}`;
  if (days < 7) return `${shortWeekdayFormat.format(date)}, ${time}`;
  return date.getFullYear() === now.getFullYear()
    ? dayMonthFormat.format(date)
    : dayMonthYearFormat.format(date);
}

const sizeFormat = new Intl.NumberFormat(undefined, {
  minimumFractionDigits: 2,
  maximumFractionDigits: 2,
});
const largeSizeFormat = new Intl.NumberFormat(undefined, { maximumFractionDigits: 0 });

// The backend's size string depends on the locale it was written in, so format from the KB count
export function formatFileSize(content: Pick<Content, 'fileSize' | 'fileSizeKb'>): string {
  const kb = content.fileSizeKb;
  if (!kb || kb <= 0) return content.fileSize;
  const mb = kb / 1024;
  if (mb < 1024) return `${(mb < 100 ? sizeFormat : largeSizeFormat).format(mb)} MB`;
  return `${sizeFormat.format(mb / 1024)} GB`;
}

export interface KillDeathCount {
  kills: number;
  deaths: number;
  goals: number;
  saves: number;
  // A highlight only holds kills, so a death count of 0 there means nothing
  showDeaths: boolean;
}

// Match stats when the game reports them, otherwise the kill, death and goal bookmarks
export function getKillDeathCount(content: Content): KillDeathCount | null {
  const matches = content.matches ?? [];
  const reported = matches.filter((m) => m.kills != null && m.deaths != null);
  if (reported.length > 0 && reported.length === matches.length) {
    return {
      kills: reported.reduce((sum, m) => sum + (m.kills ?? 0), 0),
      deaths: reported.reduce((sum, m) => sum + (m.deaths ?? 0), 0),
      goals: 0,
      saves: 0,
      showDeaths: true,
    };
  }
  const deathsOnly = matches.filter((m) => m.kills == null && m.deaths != null);
  if (deathsOnly.length > 0 && deathsOnly.length === matches.length) {
    const deaths = deathsOnly.reduce((sum, m) => sum + (m.deaths ?? 0), 0);
    if (deaths === 0) return null;
    return {
      kills: 0,
      deaths,
      goals: 0,
      saves: 0,
      showDeaths: content.type !== 'Highlight',
    };
  }
  const bookmarks = content.bookmarks ?? [];
  const kills = bookmarks.filter((b) => b.type === BookmarkType.Kill).length;
  const deaths = bookmarks.filter(
    (b) =>
      b.type === BookmarkType.Death &&
      (b.subtype as string | undefined) !== 'TeammateDeath' &&
      (b.subtype as string | undefined) !== 'PassOut',
  ).length;
  const saves = bookmarks.filter((b) => (b.type as string) === 'Save').length;
  const goalBookmarks = bookmarks.filter((b) => b.type === BookmarkType.Goal);
  // Ignore legacy duplicate HatTrick bookmarks logged at the exact same moment as the 3rd Goal
  const goalTimes = goalBookmarks
    .filter((b) => (b.subtype as string | undefined) !== 'HatTrick')
    .map((b) => parseBookmarkSeconds(b.time));
  const goals = goalBookmarks.filter((b) => {
    if ((b.subtype as string | undefined) !== 'HatTrick') return true;
    const t = parseBookmarkSeconds(b.time);
    return !goalTimes.some((gt) => Math.abs(gt - t) < 2);
  }).length;
  const isRocketLeague = content.igdbId === 11198;
  const showSaves = isRocketLeague && saves > 0;
  if (kills === 0 && deaths === 0 && goals === 0 && !showSaves) return null;
  return {
    kills,
    deaths,
    goals,
    saves: showSaves ? saves : 0,
    // In Rocket League Kill = Demolition, so showing "0 deaths" alongside a demolition is noisy
    showDeaths: content.type !== 'Highlight' && (deaths > 0 || (kills > 0 && !isRocketLeague)),
  };
}

function parseBookmarkSeconds(time: string): number {
  const parts = time.split(':').map(Number);
  if (parts.length !== 3 || parts.some((n) => !Number.isFinite(n))) return 0;
  return parts[0] * 3600 + parts[1] * 60 + parts[2];
}

// "45 seconds", "2 minutes" or "1 minute 30 seconds"
export function formatBufferLength(seconds: number): string {
  if (seconds < 60) return `${seconds} seconds`;
  const minutes = Math.floor(seconds / 60);
  const rest = seconds % 60;
  const minutesText = `${minutes} minute${minutes === 1 ? '' : 's'}`;
  return rest === 0 ? minutesText : `${minutesText} ${rest} seconds`;
}
