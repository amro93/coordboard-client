import "i18next";
import type local from "@/locales/en-US/local.json";

declare module "i18next" {
  interface CustomTypeOptions {
    defaultNS: "local";
    keySeparator: false;
    resources: { local: typeof local };
  }
}
