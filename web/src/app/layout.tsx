import type { Metadata } from "next";
import type { ReactNode } from "react";
import { NextIntlClientProvider } from "next-intl";
import { getLocale } from "next-intl/server";
import { Providers } from "@/components/providers/Providers";
import { readPublicConfig } from "@/lib/config/server";
import "@fontsource-variable/inter";
import "@fontsource-variable/jetbrains-mono";
import "material-symbols/outlined.css";
import "./globals.css";

export const metadata: Metadata = { title: "AI Hub" };

export default async function RootLayout({ children }: { children: ReactNode }) {
  const locale = await getLocale();
  return (
    <html lang={locale} suppressHydrationWarning>
      <body>
        <NextIntlClientProvider>
          <Providers config={readPublicConfig()}>{children}</Providers>
        </NextIntlClientProvider>
      </body>
    </html>
  );
}
