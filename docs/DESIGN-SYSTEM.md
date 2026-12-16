# Design system

Référence visuelle exécutable : **`docs/design/dashboard-reference.html`** (ouvrir dans un navigateur, bascule clair/sombre en haut à droite). En cas de doute sur un rendu, la maquette fait foi ; ce document en donne les règles.

## Principes

1. **Bento** : l'information vit dans des cartes indépendantes, de tailles variées, sur une grille de 12 colonnes.
2. **Une seule couleur forte** : l'accent (orange par défaut). Elle marque l'action principale, la donnée du jour, et une seule carte « héros » par écran.
3. **Des chiffres qui respirent** : les valeurs clés sont grandes, fines et serrées ; les libellés petits et gris.
4. **Arrondis généreux, ombres légères** : rien n'est anguleux, rien ne pèse.
5. **Mouvement doux et utile** : apparition échelonnée, compteurs, élévation au survol ; jamais de mouvement décoratif en boucle (sauf l'indicateur « en cours »).

## Tokens

Implémentés en variables CSS sur `:root`, redéfinis pour le sombre sous `[data-theme="dark"]` et `prefers-color-scheme`, exposés à Tailwind 4 par `@theme inline` (`src/web/src/index.css`). Les couleurs `accent*` viennent de la marque (`brand.json`) ; les autres sont fixes.

| Token | Clair | Sombre | Usage |
|---|---|---|---|
| `--bg` | `#ECEDEF` | `#0E0F11` | Fond de page |
| `--surface` | `#FFFFFF` | `#17181B` | Cartes, pilules, boutons ronds |
| `--surface-2` | `#F5F5F7` | `#1F2024` | Pistes, survol de ligne, fond de jauge |
| `--border` | `#E4E5E8` | `#26282D` | Bordures fines |
| `--text` | `#111214` | `#F3F4F6` | Texte principal |
| `--muted` | `#7B7F87` | `#9097A1` | Libellés, axes |
| `--subtle` | `#B3B6BC` | `#5B616B` | Dénominateurs, désactivé |
| `--accent` | `#F26A2E` | identique | Action principale, donnée du jour |
| `--accent-2` | `#FF8A4C` | identique | Début des dégradés d'accent |
| `--accent-soft` | `#FFE4D6` | mélange de 16 % d'accent et de `--surface` | Fonds teintés, statut « en cours » |
| `--ink` / `--ink-fg` | `#16171A` / `#FFF` | `#F3F4F6` / `#111214` | Élément actif de navigation, popovers, info-bulles (s'inverse en sombre) |
| `--success` / `-soft` | `#22C55E` / `#DCFCE7` | idem / `#12301F` | Réussi, évolution positive |
| `--danger` / `-soft` | `#EF4444` / `#FEE2E2` | idem / `#3A1717` | Échec, évolution négative |
| `--warning` | `#F59E0B` | identique | Retard, avertissement |
| `--hatch` | `#D9DBDF` | `#2C2F35` | Hachures des barres historiques |
| `--label-gray` `-orange` `-red` `-green` `-teal` `-blue` `-violet` `-pink` | `#8B9099` `#F26A2E` `#EF4444` `#22C55E` `#14B8A6` `#3B82F6` `#8B5CF6` `#EC4899` | identiques | Couleur d'un groupe ou d'une étiquette d'agent (F44) : palette fermée de l'API, affichée en pastille à côté du nom (le texte garde la couleur principale) |
| `--radius-card` | `26px` | | Cartes |
| `--radius-pill` | `999px` | | Pilules, boutons, badges |
| `--shadow` | 2 couches très légères | `0 1px 2px` | Cartes au repos |
| `--shadow-hover` | ombre portée large et douce | | Cartes et boutons au survol |

Espacements : grille de 4 px ; gouttière bento 16 px ; padding de carte 22 px ; marges de page 24 px (16 px mobile).

## Typographie

| Rôle | Police | Taille / graisse | Particularités |
|---|---|---|---|
| Champ de recherche d'en-tête | Plus Jakarta Sans | 32 px / 500 | Espacement -0,02 em, placeholder couleur texte |
| KPI d'en-tête | Plus Jakarta Sans | 34 px / 600 | Chiffres tabulaires, -0,03 em |
| Valeur principale de carte | Plus Jakarta Sans | 40 px / 600 | |
| Chiffre de carte héros | Plus Jakarta Sans | 54 px / 500 | -0,04 em, interligne 1 |
| Titre de carte | Plus Jakarta Sans | 16 px / 600 | |
| Texte courant | Plus Jakarta Sans | 13 à 14 px / 400-500 | |
| Libellés, axes | Plus Jakarta Sans | 11 à 12 px / 400 | `--muted` |
| Données techniques | JetBrains Mono | 11,5 px / 500 | Tailles, durées, heures, chemins |

Les polices sont auto-hébergées dans l'application (pas d'appel à Google Fonts en production) et remplaçables par la marque.

## Composants

| Composant | Description | Dans la maquette |
|---|---|---|
| `TopBar` | Pastille de marque, `PillNav` centrée, actions à droite | En-tête |
| `PillNav` | Conteneur pilule blanc ; élément actif en pilule `--ink` | Navigation |
| `ThemeToggle` | Segment de deux boutons ronds soleil/lune | En-tête |
| `IconButton` | Rond 42 px, fond surface, ombre, pastille d'alerte accent | Notifications, paramètres |
| `HeaderSearch` | Grand champ souligné + bouton rond loupe (décoratif en v1, palette Ctrl+K non réalisée) | Sous l'en-tête |
| `KpiStat` | Libellé gris, grand chiffre animé, `DeltaBadge` | Ligne KPI |
| `DeltaBadge` | Pilule pleine vert/rouge, texte blanc 11 px gras | « +8% » |
| `Card` | Surface, rayon 26 px, padding 22 px, ombre, élévation de 5 px au survol | Toutes les cartes |
| `CardHeader` | Titre à gauche, `CircleAction` (+, ↗) ou `Pill` de filtre à droite | |
| `CircleAction` | Rond 32 px bordé, s'inverse en `--ink` au survol | « + », « ↗ » |
| `HeroCard` | Carte en dégradé `--accent-2` vers `--accent`, texte blanc, bouton blanc, grand chiffre en bas, disque décoratif translucide | « Sauvegardes en cours » |
| `Pill` | Bordure fine, 12 px, chevron, sert de sélecteur | « 14 derniers jours » |
| `StatusBadge` | Pilule teintée : réussi (success-soft), échec (danger-soft), en cours (accent-soft + point pulsant) | Tableau |
| `Gauge` | Arc semi-circulaire épais en dégradé d'accent, aiguille `--ink` | Santé |
| `RingProgress` | Anneau 12 px, accent, extrémité arrondie | Espace Drive |
| `HatchedBarChart` | Barres arrondies hachurées 135°, barre courante pleine accent avec marqueur et info-bulle `--ink` | Volume ajouté |
| `DayStrip` | Flèches rondes, jours en pilules, jour courant en `--ink` | Prochaines exécutions |
| `HeatDots` | Grille de pastilles rondes, intensité en 3 niveaux d'accent | Prochaines exécutions |
| `InkPopover` | Carte `--ink` arrondie 20 px, bouton de fermeture rond, puces | Popover d'exécution |
| `StackedNotes` | 3 cartes superposées en perspective, se déploient au survol | À surveiller |
| `SegmentLegend` | Légende en pilule avec segment actif | Fichiers / Bases |
| `PlatformChip` | Rond bordé avec icône et compteur en pastille | Linux, Windows, bases |
| `ToastPill` | Pilule avec icône ronde teintée, titre et sous-titre | Dernier échec |
| `DataTable` | En-têtes gris sans fond, lignes séparées par une bordure fine, survol `--surface-2` | Exécutions récentes |

Ce tableau décrit la maquette. Les composants réalisés sont dans `src/web/src/components/ui/` ; `HatchedBarChart` est réalisé par `VolumeChart` et `DayStrip` par `UpcomingCard` (`src/web/src/dashboard/`) ; `HeatDots`, `InkPopover`, `SegmentLegend` et un `DataTable` générique ne sont pas réalisés en v1.

Les composants de base (Dialog, Tabs, champs...) sont écrits dans le style de shadcn/ui avec ces tokens : rayon pilule pour les contrôles, 26 px pour les surfaces, popovers et info-bulles en `--ink`.

## Grille bento du tableau de bord

| Ligne | Cartes (colonnes sur 12) |
|---|---|
| 1 | Santé (4), Héros (2), À surveiller (3), Espace (3) |
| 2 | Volume ajouté (5), Prochaines exécutions (7) |
| 3 | Exécutions récentes (12) |

Points de rupture : 6 colonnes par carte sous 1100 px (lignes 2 et 3 en pleine largeur), une colonne sous 720 px (navigation repliée, popover en ligne, tableau défilant horizontalement).

Les autres pages réutilisent la même grammaire : en-tête de page (titre + actions en pilules), puis cartes bento ou une grande carte contenant tableau ou formulaire.

## Mouvement (framer-motion)

| Interaction | Réglage |
|---|---|
| Apparition des cartes | Opacité 0 vers 1 et translation 14 px vers 0, 600 ms, `cubic-bezier(.2,.8,.2,1)`, décalage de 50 ms entre cartes |
| Survol de carte | Translation -5 px, ombre `--shadow-hover`, 250 ms (`whileHover={{ y: -5 }}`) |
| Compteurs (KPI, chiffres clés) | Compte de 0 à la valeur, 1,2 s, easing cubique sortant ; mise à jour animée quand la valeur change en temps réel |
| Jauge, anneau, barres de progression | Remplissage depuis 0, 1,2 à 1,4 s |
| Histogramme | Barres qui montent avec 45 ms de décalage |
| Boutons ronds, pastilles | Échelle 1,04 à 1,12 au survol |
| Statut « en cours » | Point pulsant 1,2 s, seul mouvement en boucle autorisé |
| `prefers-reduced-motion` | Toutes les animations désactivées, états finaux affichés directement |

## Règles

- Une seule `HeroCard` par écran.
- L'accent n'est jamais utilisé pour un état d'échec ou d'alerte (rouge et ambre réservés).
- Pas de couleur codée en dur dans un composant : uniquement les tokens.
- Les icônes de services tiers (Google Drive, Docker, etc.) ne reprennent pas leurs logos officiels : icônes génériques lucide-react.
- Contraste AA vérifié pour le texte blanc sur l'accent de marque ; si une marque choisit un accent trop clair, `accentForeground` doit passer en sombre. Ce choix revient au propriétaire de la marque : aucun contrôle automatique n'est fait à l'enregistrement.
