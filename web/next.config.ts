import type { NextConfig } from "next";
import createNextIntlPlugin from "next-intl/plugin";

// Cache Components is off on purpose: every screen reads the locale/theme cookie and fetches
// its data on the client (the API is behind OIDC + MSW in mock mode), so there is nothing for
// the static shell to cache yet. Revisit when server-side data fetching is added.
const nextConfig: NextConfig = {
  reactStrictMode: true,
  // Self-contained server bundle for the Docker image (see Dockerfile).
  output: process.env.NEXT_OUTPUT === "server" ? undefined : "standalone",
  turbopack: {
    rules: {
      "*.css": {
        loaders: ["@tailwindcss/turbopack"],
        as: "*.css",
      },
    },
  },
};

const withNextIntl = createNextIntlPlugin("./src/i18n/request.ts");

export default withNextIntl(nextConfig);
