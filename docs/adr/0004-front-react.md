# ADR-0004 : React + Tailwind + shadcn/ui pour le front

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

Exigence d'une interface soignée et moderne, sans préférence de framework.

## Décision

SPA **React + TypeScript + Vite**, **Tailwind CSS**, composants **shadcn/ui**, icônes lucide-react, graphiques Recharts, animations framer-motion, données via TanStack Query, routage react-router, traductions react-i18next ; formulaires gérés par l'état React (react-hook-form et zod, envisagés au départ, n'ont pas été utilisés). Servie en statique par le serveur ASP.NET Core (même origine, cookies `SameSite=Strict`).

## Direction visuelle

Style bento clair à accent orange, décrit dans `DESIGN-SYSTEM.md` (révision du 2026-12-07, remplace la direction « sombre graphite » initiale).

## Conséquences

- Écosystème de composants riche pour une UI « console » élégante.
- Build front intégré au Dockerfile serveur.
- Pas de CORS à gérer (même origine).

## Alternatives écartées

- **Blazor** : cohérent avec .NET, mais écosystème de composants visuels moins riche pour le rendu visé.
