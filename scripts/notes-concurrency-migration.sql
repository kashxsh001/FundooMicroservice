-- Safe, additive migration for an existing NotesDb. It preserves notes and labels.
ALTER TABLE notes
    ADD COLUMN IF NOT EXISTS version bigint NOT NULL DEFAULT 1;

CREATE TABLE IF NOT EXISTS note_collaborators (
    note_id uuid NOT NULL REFERENCES notes(id) ON DELETE CASCADE,
    user_id uuid NOT NULL,
    shared_by_user_id uuid NOT NULL,
    created_at_utc timestamp with time zone NOT NULL DEFAULT now(),
    PRIMARY KEY (note_id, user_id)
);

CREATE INDEX IF NOT EXISTS ix_note_collaborators_user_id
    ON note_collaborators (user_id);
