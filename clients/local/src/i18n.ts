import i18n from "i18next";
import { initReactI18next } from "react-i18next";
import local from "@/locales/en-US/local.json";

export const defaultNS = "local";
export const resources = { "en-US": { local } } as const;

void i18n.use(initReactI18next).init({
  lng: "en-US",
  fallbackLng: "en-US",
  defaultNS,
  ns: [defaultNS],
  resources,
  keySeparator: false,
  interpolation: { escapeValue: false },
});

export default i18n;
