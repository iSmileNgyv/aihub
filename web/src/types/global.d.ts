import type messages from "../../messages/az.json";
import type { Locale } from "@/i18n/config";

// Typed messages: a t("key") that does not exist in az.json is a TypeScript error.
declare module "next-intl" {
  interface AppConfig {
    Locale: Locale;
    Messages: typeof messages;
  }
}
