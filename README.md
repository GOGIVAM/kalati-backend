# kalati-backend — API Gateway .NET

> Dépôt : **[GOGIVAM/kalati-backend](https://github.com/GOGIVAM/kalati-backend)**

API Gateway ASP.NET Core 8 pour le système KALATI-RAG de CAMRAIL.  
Gère l'authentification JWT ES256, le contrôle d'accès RBAC, le journal d'audit chaîné SHA-256, et sert de proxy contrôlé vers le [service IA Python](https://github.com/GOGIVAM/kalati-chat-moteur).

---

## Dépôts du projet

| Composant | Dépôt | Description |
|-----------|-------|-------------|
| **Ce dépôt** | [kalati-backend](https://github.com/GOGIVAM/kalati-backend) | API Gateway — JWT, RBAC, audit |
| Service IA | [kalati-chat-moteur](https://github.com/GOGIVAM/kalati-chat-moteur) | Pipeline RAG Python |
| Interface | [kalati-frontend](https://github.com/GOGIVAM/kalati-frontend) | SPA React |

---

## Stack technique

| Couche | Choix |
|--------|-------|
| Framework | ASP.NET Core 8 |
| Authentification | JWT ES256 (clé privée locale) |
| Base de données | PostgreSQL (Entity Framework Core) |
| Cache / JWT blacklist | Redis |
| Documentation | Swagger (Swashbuckle) |
| Audit | Journal SHA-256 chaîné (JSONL) |

---

## Démarrage rapide (local)

Prérequis : .NET 8 SDK, Docker Desktop, [kalati-chat-moteur](https://github.com/GOGIVAM/kalati-chat-moteur) en cours d'exécution sur le port 8000.

```bash
git clone https://github.com/GOGIVAM/kalati-backend.git
cd kalati-backend

# 1. PostgreSQL via Docker
docker run -d --name kalati-postgres \
  -e POSTGRES_DB=kalati \
  -e POSTGRES_USER=postgres \
  -e POSTGRES_PASSWORD=postgres \
  -p 5432:5432 postgres:16-alpine

# 2. Générer la clé ES256 (une seule fois)
mkdir keys
# Linux / macOS / Git Bash :
openssl ecparam -name prime256v1 -genkey -noout \
  | openssl pkcs8 -topk8 -nocrypt -out keys/kalati-es256.pem
# Windows PowerShell :
# & "C:\Program Files\Git\usr\bin\openssl.exe" ecparam -name prime256v1 -genkey -noout |
#   & "C:\Program Files\Git\usr\bin\openssl.exe" pkcs8 -topk8 -nocrypt -out keys/kalati-es256.pem

# 3. Configuration locale (ignorée par git)
# Créer appsettings.Local.json (voir ci-dessous)

# 4. Certificat HTTPS de développement (une seule fois)
dotnet dev-certs https --trust

# 5. Démarrer
dotnet run
```

Swagger disponible sur `http://localhost:5285/swagger`

---

## Configuration

### `appsettings.Local.json` (à créer, ignoré par git)

```json
{
  "ConnectionStrings": {
    "Default": "Host=localhost;Port=5432;Database=kalati;Username=postgres;Password=postgres"
  },
  "Auth": {
    "CookieSecure": false
  },
  "Rag": {
    "BaseUrl": "http://localhost:8000",
    "UseStub": false
  }
}
```

> `"UseStub": true` — bypasse le service IA Python. Utile pour travailler sur l'authentification et le frontend sans que le moteur RAG soit démarré.

### Paramètres principaux (`appsettings.json`)

| Section | Clé | Description |
|---------|-----|-------------|
| `Auth` | `PrivateKeyPath` | Chemin vers `keys/kalati-es256.pem` |
| `Auth` | `AccessTokenHours` | Durée de session (défaut : 8h) |
| `Auth` | `Transport` | `header` ou `cookie` |
| `Auth` | `AllowedOrigins` | CORS — origines autorisées du frontend |
| `Rag` | `BaseUrl` | URL du [service IA Python](https://github.com/GOGIVAM/kalati-chat-moteur) |
| `Rag` | `UseStub` | `true` pour bypasser le service IA |
| `Rag` | `FaithfulnessThreshold` | Seuil de fidélité (défaut : 0.90) |
| `Database` | `Seed` | `true` pour créer les données initiales au premier démarrage |

---

## Endpoints principaux

| Méthode | Route | Rôle requis | Description |
|---------|-------|-------------|-------------|
| POST | `/api/auth/login` | — | Connexion matricule + mot de passe |
| GET | `/api/auth/me` | Tout | Profil de l'utilisateur connecté |
| POST | `/api/auth/logout` | Tout | Invalidation du token |
| POST | `/api/search` | AGENT | Recherche RAG (proxy vers le moteur IA) |
| GET | `/api/search/stream` | AGENT | Recherche RAG en streaming SSE |
| GET | `/api/documents` | AGENT | Liste des documents accessibles |
| POST | `/api/documents` | ADMIN | Soumettre un document à l'ingestion |
| GET | `/api/conversations` | AGENT | Historique des conversations |
| GET | `/api/audit` | AUDITEUR | Journal d'audit |
| GET | `/api/audit/verify` | AUDITEUR | Vérification de la chaîne SHA-256 |
| GET | `/api/admin/agents` | ADMIN | Gestion des agents |
| GET | `/api/health` | — | Health check |

Contrat d'API complet : voir [kalati-frontend/API_CONTRACT.md](https://github.com/GOGIVAM/kalati-frontend/blob/master/API_CONTRACT.md)

---

## Structure du projet

```
Controllers/          # Endpoints HTTP
Contracts/            # DTOs (requêtes / réponses)
Infrastructure/
  Auth/               # JWT ES256, blacklist Redis
  Rag/                # Client HTTP vers kalati-chat-moteur
  Persistence/        # Entity Framework (PostgreSQL)
  Audit/              # Journal SHA-256 chaîné
keys/                 # Clé ES256 privée (ignorée par git)
appsettings.json
appsettings.Development.json
appsettings.Local.json   # Configuration locale (à créer, ignorée par git)
```

---

## Contrôle d'accès (RBAC)

| Rôle | Accès |
|------|-------|
| `AGENT` | Chat, bibliothèque, historique, préférences |
| `AUDITEUR` | + Journal d'audit, métriques (lecture) |
| `ADMIN` | + Gestion des agents, grades, départements, catégories, ingestion |

L'accès aux documents est filtré par **grade** (1–10), **département** et **catégories documentaires** attribués à chaque agent. Ce filtre est appliqué au niveau de la requête Qdrant dans le [service IA](https://github.com/GOGIVAM/kalati-chat-moteur) — non contournable depuis le frontend.

---

## Liens

- [Service IA Python — kalati-chat-moteur](https://github.com/GOGIVAM/kalati-chat-moteur)
- [Frontend React — kalati-frontend](https://github.com/GOGIVAM/kalati-frontend)
- [Contrat d'API frontend ↔ backend](https://github.com/GOGIVAM/kalati-frontend/blob/master/API_CONTRACT.md)
- [Guide de déploiement local](https://github.com/GOGIVAM/kalati-chat-moteur/blob/main/DEPLOY_LOCAL.md)
