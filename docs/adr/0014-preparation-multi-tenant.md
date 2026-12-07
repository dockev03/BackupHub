# ADR-0014 : Préparation au multi-tenant

- **Statut** : Accepté
- **Date** : 2026-12-07
- **Amende** : ADR-0009

## Contexte

L'ADR-0009 retient le modèle « une instance = un propriétaire » et reporte le multi-tenant (F50 à F52). L'outil reste gratuit et MIT, mais une offre hébergée (SaaS) pourrait être proposée plus tard. Une telle offre demande soit une instance par client, déjà possible, soit une instance partagée entre plusieurs clients isolés les uns des autres.

Ajouter la notion de tenant après coup obligerait à migrer toutes les entités et à reprendre chaque requête. À la sous-étape 1c, seules les tables d'Identity et d'audit existent : le coût est minimal maintenant.

## Décision

**Le modèle de données et l'accès aux données sont multi-tenant dès la v1. L'expérience reste mono-tenant** : un seul tenant, créé automatiquement, aucune gestion de tenants dans l'interface.

1. **Entité `Tenant`** : un tenant par défaut est créé au premier démarrage, avant l'assistant de setup. L'administrateur initial y est rattaché.
2. **`TenantId` porté directement** par chaque entité appartenant à un tenant, y compris les entités filles (`JobRun`, `AgentCertificate`...). Le tenant n'est jamais déduit seulement par jointure : le filtre s'applique table par table, en défense en profondeur.
3. **`ITenantContext`** (couche Application) donne le tenant courant. Il est résolu :
   - pour l'UI, depuis la claim de tenant posée à la connexion ;
   - pour un agent, depuis son certificat mTLS (`agentId` puis `Agent.TenantId`), jamais depuis un champ de message ;
   - pour un traitement de fond (planification, purge), explicitement par le code qui itère sur les tenants.
   
   **Fermeture par défaut** : un accès aux données d'un tenant sans tenant résolu lève une exception.
4. **Filtres de requête globaux EF Core** sur toutes les entités d'un tenant. À l'enregistrement, un intercepteur renseigne `TenantId` et refuse toute entité dont le `TenantId` diffère du tenant courant ou serait modifié. `IgnoreQueryFilters` n'est permis que dans des services de plateforme identifiés et testés.
5. **Index uniques préfixés par `TenantId`** (noms d'agents, de jobs, de destinations...). Exception : l'e-mail et le nom d'utilisateur Identity restent uniques sur toute l'instance. Un compte appartient à un seul tenant et la connexion ne demande pas de choisir un tenant.
6. **Secrets cloisonnés** : la chaîne de « purpose » Data Protection inclut le `TenantId`, ce qui dérive une sous-clé par tenant. Un secret chiffré pour un tenant est indéchiffrable dans le contexte d'un autre.
7. **Audit** : `AuditEntry.TenantId` est nullable. `null` désigne un événement de plateforme (démarrage en HTTP pur, par exemple). En v1, l'administrateur du tenant par défaut est aussi l'opérateur de la plateforme et voit ces événements.
8. **Inchangé en v1** :
   - une seule CA interne pour l'instance ;
   - une marque par instance (`BrandSettings` reste global) ;
   - rôles `Admin` et `Viewer`, désormais limités à leur tenant ;
   - les données sauvegardées ne transitent toujours pas par le serveur.

## Conséquences

- Toute nouvelle entité appartenant à un tenant porte `TenantId`, est couverte par le filtre global et par un test d'isolation (checklist de `SECURITY.md`).
- Le socle est livré par la sous-étape **1e**, avant la phase 02. Les phases suivantes ajoutent `TenantId` à leurs entités au fil de l'eau.
- Le passage au SaaS demandera encore :
  - la gestion des tenants et l'inscription ;
  - un rôle d'opérateur de plateforme distinct ;
  - une marque par tenant ;
  - des quotas et une limitation de débit par tenant ;
  - une revue de sécurité dédiée (OAuth Google, RGPD).
  
  Ces chantiers évitent une migration de toutes les tables.
- Léger surcoût permanent : une colonne et un index par table, un filtre par requête.

## Alternatives écartées

- **Rester mono-tenant (ADR-0009 seul)** : le passage au SaaS imposerait une migration et une reprise de toutes les requêtes, avec un risque de fuite entre clients en cas d'oubli.
- **Une base ou un schéma PostgreSQL par tenant** : isolation forte, mais migrations et connexions multipliées. Disproportionné pour une offre qui n'existe pas encore. Rien n'empêche d'héberger une instance par client.
- **Tenant déduit par jointure depuis l'entité racine** : un oubli de jointure suffit à exposer des données. Le filtre direct par table est plus sûr.
