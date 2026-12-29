import { useTranslation } from "react-i18next";
import { useTheme, type ThemeMode } from "@/components/theme/theme-provider";
import { accents, fonts, type DensityMode } from "@/components/theme/appearance-options";
import { cn } from "@/lib/cn";
import { HintButton, Tooltip } from "@/components/tooltip";

const MODES: ThemeMode[] = ["light", "system", "dark"];
const DENSITIES: DensityMode[] = ["comfortable", "compact"];

/** The Appearance section of the shell: theme mode, accent, font, density and reduced motion (dashboard provider). */
export function AppearanceSection() {
  const { t } = useTranslation();
  const { mode, setMode, accent, setAccent, font, setFont, density, setDensity, reducedMotion, setReducedMotion } = useTheme();

  return (
    <section
      id="appearance-panel"
      aria-label={t("appearance.title")}
      data-testid="appearance-section"
      className="mt-3 rounded-lg border bg-card p-4 text-foreground shadow-sm"
    >
      <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-5">
        <div>
          <p className="mb-1.5 text-xs font-semibold">{t("appearance.mode")}</p>
          <div role="group" aria-label={t("appearance.mode")} className="flex flex-wrap gap-1">
            {MODES.map((m) => (
              <HintButton
                hint={t("hint.theme")}
                key={m}
                type="button"
                aria-pressed={mode === m}
                onClick={() => setMode(m)}
                className={cn(
                  "rounded-md border px-2 py-1 text-xs font-medium focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary",
                  mode === m ? "border-primary bg-primary text-primary-foreground" : "bg-card hover:bg-muted",
                )}
              >
                {t(`appearance.${m}`)}
              </HintButton>
            ))}
          </div>
        </div>

        <div>
          <p className="mb-1.5 text-xs font-semibold">{t("appearance.accent")}</p>
          <div role="group" aria-label={t("appearance.accent")} className="flex flex-wrap items-center gap-1.5">
            {accents.map((a) => (
              <HintButton
                hint={a.label}
                key={a.id}
                type="button"
                aria-label={`${a.label} ${t("appearance.accentSuffix")}`}
                aria-pressed={accent === a.id}
                onClick={() => setAccent(a.id)}
                className={cn(
                  "size-6 rounded-full border-2 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary",
                  accent === a.id ? "border-foreground" : "border-border",
                )}
                style={{ backgroundColor: a.swatch }}
              />
            ))}
          </div>
        </div>

        <div>
          <label htmlFor="appearance-font" className="block text-xs font-semibold">
            {t("appearance.font")}
          </label>
          <Tooltip text={t("hint.font")}>
            <select
              id="appearance-font"
              value={font}
              onChange={(e) => setFont(e.target.value)}
              className="mt-1.5 block w-full rounded-md border bg-card px-2 py-1 text-xs"
            >
              {fonts.map((f) => (
                <option key={f.id} value={f.id}>
                  {f.label}
                </option>
              ))}
            </select>
          </Tooltip>
        </div>

        <div>
          <label htmlFor="appearance-density" className="block text-xs font-semibold">
            {t("appearance.density")}
          </label>
          <Tooltip text={t("hint.density")}>
            <select
              id="appearance-density"
              value={density}
              onChange={(e) => setDensity(e.target.value as DensityMode)}
              className="mt-1.5 block w-full rounded-md border bg-card px-2 py-1 text-xs"
            >
              {DENSITIES.map((d) => (
                <option key={d} value={d}>
                  {t(`appearance.${d}`)}
                </option>
              ))}
            </select>
          </Tooltip>
        </div>

        <label className="flex items-center gap-2 self-end text-xs font-semibold">
          <input
            type="checkbox"
            checked={reducedMotion}
            onChange={(e) => setReducedMotion(e.target.checked)}
            className="size-4"
          />
          {t("appearance.reducedMotion")}
        </label>
      </div>
    </section>
  );
}
