# Spike gRPC + mTLS (phase 00)

Code jetable qui valide l'ADR-0002. Il peut être supprimé une fois la phase 02 livrée ;
les conclusions sont consignées dans `docs/adr/0002-communication-agents.md`.

| Projet | Rôle |
|---|---|
| `Spike.Contracts` | `spike.proto` : `PublicPing` (anonyme), `SecurePing` et `Connect` (flux bidirectionnel, certificat exigé) |
| `Spike.Server` | CA de test en code, Kestrel sur port dédié, `ClientCertificateMode.AllowCertificate`, authentification par certificat épinglée sur la CA |
| `Spike.Client` | Canal épinglé sur la CA, connexion résiliente (heartbeat, backoff exponentiel plafonné avec gigue, échec d'authentification fatal) |
| `Spike.Tests` | Tests automatisés, dont un proxy TCP qui coupe les connexions pour simuler une panne réseau |

## Lancer les tests

```bash
dotnet test --project spikes/grpc-mtls/Spike.Tests
```

## Démonstration manuelle

```bash
dotnet run --project spikes/grpc-mtls/Spike.Server -- 5443 ./spike-certs
dotnet run --project spikes/grpc-mtls/Spike.Client -- https://localhost:5443 ./spike-certs/ca.pem ./spike-certs/agent-demo.pfx
```

Remplacer `agent-demo.pfx` par `agent-rogue.pfx` (autre CA) ou l'omettre : `SecurePing` est refusé (`Unauthenticated`).

## Publication

```bash
# Self-contained, single-file, trimmed
dotnet publish spikes/grpc-mtls/Spike.Client -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true -p:EnableCompressionInSingleFile=true
# Native AOT (nécessite clang sur la machine de build, pas de compilation croisée d'OS)
dotnet publish spikes/grpc-mtls/Spike.Client -c Release -r linux-x64 -p:PublishAot=true
```
