namespace Memorarias.Infrastructure.Sqlite;

/// <summary>Migrations por <c>PRAGMA user_version</c>. Cada item é uma versão; nunca editar uma já publicada.</summary>
internal static class Schema
{
    public static readonly string[] Migrations =
    [
        // v1: páginas, histórico de versões e índice full-text
        """
        CREATE TABLE pages (
            id          INTEGER PRIMARY KEY,
            workspace   TEXT NOT NULL,
            project     TEXT NOT NULL,
            path        TEXT NOT NULL COLLATE NOCASE,
            title       TEXT NOT NULL,
            body        TEXT NOT NULL,
            tags        TEXT NOT NULL DEFAULT '',
            content_hash TEXT NOT NULL,
            version     INTEGER NOT NULL,
            updated_at  TEXT NOT NULL,
            UNIQUE (workspace, project, path)
        );

        CREATE TABLE page_versions (
            id           INTEGER PRIMARY KEY,
            page_id      INTEGER NOT NULL REFERENCES pages(id) ON DELETE CASCADE,
            version      INTEGER NOT NULL,
            title        TEXT NOT NULL,
            body         TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            created_at   TEXT NOT NULL,
            UNIQUE (page_id, version)
        );

        CREATE VIRTUAL TABLE pages_fts USING fts5(
            title, body, tags,
            content = 'pages', content_rowid = 'id',
            tokenize = 'unicode61 remove_diacritics 2'
        );

        CREATE TRIGGER pages_ai AFTER INSERT ON pages BEGIN
            INSERT INTO pages_fts(rowid, title, body, tags) VALUES (new.id, new.title, new.body, new.tags);
        END;
        CREATE TRIGGER pages_ad AFTER DELETE ON pages BEGIN
            INSERT INTO pages_fts(pages_fts, rowid, title, body, tags) VALUES ('delete', old.id, old.title, old.body, old.tags);
        END;
        CREATE TRIGGER pages_au AFTER UPDATE ON pages BEGIN
            INSERT INTO pages_fts(pages_fts, rowid, title, body, tags) VALUES ('delete', old.id, old.title, old.body, old.tags);
            INSERT INTO pages_fts(rowid, title, body, tags) VALUES (new.id, new.title, new.body, new.tags);
        END;
        """,
        // v2: sessões, observações (com chave de idempotência) e handoffs
        """
        CREATE TABLE sessions (
            id               TEXT PRIMARY KEY,
            agent            TEXT NOT NULL,
            workspace        TEXT NOT NULL,
            project          TEXT NOT NULL,
            started_at       TEXT NOT NULL,
            last_activity_at TEXT NOT NULL,
            ended_at         TEXT
        );

        CREATE TABLE observations (
            id              INTEGER PRIMARY KEY,
            session_id      TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            kind            TEXT NOT NULL,
            title           TEXT NOT NULL,
            body            TEXT NOT NULL,
            at              TEXT NOT NULL,
            idempotency_key TEXT NOT NULL UNIQUE
        );
        CREATE INDEX ix_observations_session ON observations (session_id, id);

        CREATE TABLE handoffs (
            id          INTEGER PRIMARY KEY,
            session_id  TEXT NOT NULL UNIQUE REFERENCES sessions(id) ON DELETE CASCADE,
            workspace   TEXT NOT NULL,
            project     TEXT NOT NULL,
            summary     TEXT NOT NULL,
            created_at  TEXT NOT NULL,
            consumed_at TEXT
        );
        CREATE INDEX ix_handoffs_open ON handoffs (workspace, project, consumed_at, created_at);
        """,
        // v3: marca de consolidação (quando o LLM já extraiu conhecimento durável da sessão)
        """
        ALTER TABLE sessions ADD COLUMN consolidated_at TEXT;
        CREATE INDEX ix_sessions_pending ON sessions (ended_at) WHERE ended_at IS NOT NULL AND consolidated_at IS NULL;
        """,
        // v4: tipo do escopo (projetos/areas). Sessões e handoffs ganham a coluna; pages é reconstruída porque a chave única passa a incluir
        // o tipo. Os ids são preservados, então o índice FTS (conteúdo externo) continua valendo. page_versions sai primeiro para a remoção de pages não cascatear.
        """
        ALTER TABLE sessions ADD COLUMN category TEXT NOT NULL DEFAULT 'projetos';
        ALTER TABLE handoffs ADD COLUMN category TEXT NOT NULL DEFAULT 'projetos';
        DROP INDEX ix_handoffs_open;
        CREATE INDEX ix_handoffs_open ON handoffs (workspace, category, project, consumed_at, created_at);

        CREATE TABLE pages_v4 (
            id          INTEGER PRIMARY KEY,
            workspace   TEXT NOT NULL,
            category    TEXT NOT NULL DEFAULT 'projetos',
            project     TEXT NOT NULL,
            path        TEXT NOT NULL COLLATE NOCASE,
            title       TEXT NOT NULL,
            body        TEXT NOT NULL,
            tags        TEXT NOT NULL DEFAULT '',
            content_hash TEXT NOT NULL,
            version     INTEGER NOT NULL,
            updated_at  TEXT NOT NULL,
            UNIQUE (workspace, category, project, path)
        );
        INSERT INTO pages_v4 (id, workspace, category, project, path, title, body, tags, content_hash, version, updated_at)
            SELECT id, workspace, 'projetos', project, path, title, body, tags, content_hash, version, updated_at FROM pages;

        CREATE TABLE page_versions_v4 (
            id           INTEGER PRIMARY KEY,
            page_id      INTEGER NOT NULL REFERENCES pages_v4(id) ON DELETE CASCADE,
            version      INTEGER NOT NULL,
            title        TEXT NOT NULL,
            body         TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            created_at   TEXT NOT NULL,
            UNIQUE (page_id, version)
        );
        INSERT INTO page_versions_v4 (id, page_id, version, title, body, content_hash, created_at)
            SELECT id, page_id, version, title, body, content_hash, created_at FROM page_versions;

        DROP TABLE page_versions;
        DROP TABLE pages;
        ALTER TABLE pages_v4 RENAME TO pages;
        ALTER TABLE page_versions_v4 RENAME TO page_versions;

        CREATE TRIGGER pages_ai AFTER INSERT ON pages BEGIN
            INSERT INTO pages_fts(rowid, title, body, tags) VALUES (new.id, new.title, new.body, new.tags);
        END;
        CREATE TRIGGER pages_ad AFTER DELETE ON pages BEGIN
            INSERT INTO pages_fts(pages_fts, rowid, title, body, tags) VALUES ('delete', old.id, old.title, old.body, old.tags);
        END;
        CREATE TRIGGER pages_au AFTER UPDATE ON pages BEGIN
            INSERT INTO pages_fts(pages_fts, rowid, title, body, tags) VALUES ('delete', old.id, old.title, old.body, old.tags);
            INSERT INTO pages_fts(rowid, title, body, tags) VALUES (new.id, new.title, new.body, new.tags);
        END;
        """,
        // v5: vetores da busca semântica. Presos ao hash do conteúdo (não ao id da página), então o reindex, que recria as páginas,
        // não perde o trabalho já feito. Um conteúdo pode ter vários trechos; o vetor é float32 little-endian com norma 1.
        """
        CREATE TABLE page_vectors (
            content_hash TEXT NOT NULL,
            model        TEXT NOT NULL,
            chunk        INTEGER NOT NULL,
            dims         INTEGER NOT NULL,
            vector       BLOB NOT NULL,
            PRIMARY KEY (content_hash, model, chunk)
        ) WITHOUT ROWID;
        """,
    ];
}
