-- PostgreSQL: initial storage contract. Apply only after server authentication and
-- migration orchestration have been reviewed. No credentials or sample users.
BEGIN;
CREATE SCHEMA IF NOT EXISTS archive;
CREATE TABLE archive.accounts (
    id uuid PRIMARY KEY,
    phone text NOT NULL UNIQUE,
    email text NOT NULL UNIQUE,
    display_name text NOT NULL,
    job_title text NOT NULL,
    department text NOT NULL,
    role text NOT NULL CHECK (role IN ('employee','administrator','owner')),
    approval text NOT NULL CHECK (approval IN ('pending','accepted','rejected')),
    disabled boolean NOT NULL DEFAULT false,
    password_hash text NOT NULL,
    must_change_password boolean NOT NULL DEFAULT true,
    credential_version bigint NOT NULL DEFAULT 1,
    created_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE archive.device_leases (
    user_id uuid PRIMARY KEY REFERENCES archive.accounts(id),
    device_id uuid NOT NULL,
    generation bigint NOT NULL,
    verified_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    CHECK (expires_at > verified_at AND expires_at <= verified_at + interval '3 hours')
);
CREATE TABLE archive.document_metadata (
    user_id uuid NOT NULL REFERENCES archive.accounts(id),
    id uuid NOT NULL,
    revision bigint NOT NULL CHECK (revision > 0),
    kind text NOT NULL,
    title text NOT NULL,
    document_number text NOT NULL,
    project text NOT NULL,
    network text NOT NULL,
    counterparty text NOT NULL,
    status text NOT NULL,
    total_amount numeric,
    quantity_totals jsonb NOT NULL DEFAULT '{}'::jsonb,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (user_id,id)
);
CREATE INDEX document_metadata_user_updated ON archive.document_metadata(user_id,updated_at,id);
CREATE TABLE archive.document_vault (
    user_id uuid NOT NULL,
    document_id uuid NOT NULL,
    encrypted_payload bytea NOT NULL,
    PRIMARY KEY (user_id,document_id),
    FOREIGN KEY (user_id,document_id) REFERENCES archive.document_metadata(user_id,id)
);
CREATE TABLE archive.attachment_manifest (
    user_id uuid NOT NULL,
    document_id uuid NOT NULL,
    id uuid NOT NULL,
    storage_key text NOT NULL UNIQUE,
    ciphertext_sha256 text NOT NULL,
    ciphertext_length bigint NOT NULL CHECK(ciphertext_length > 0),
    PRIMARY KEY (user_id,id),
    FOREIGN KEY(user_id,document_id) REFERENCES archive.document_metadata(user_id,id)
);
CREATE TABLE archive.sync_receipts (
    user_id uuid NOT NULL REFERENCES archive.accounts(id),
    operation_id uuid NOT NULL,
    payload_sha256 text NOT NULL,
    result_revision bigint NOT NULL,
    accepted_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY(user_id,operation_id)
);
-- Admin/owner audit projection deliberately has no body, old values, attachment
-- names, justifications, credentials, message text, or document previews.
CREATE TABLE archive.activity_metadata (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    actor_id uuid NOT NULL REFERENCES archive.accounts(id),
    action_code text NOT NULL,
    document_id uuid,
    occurred_at timestamptz NOT NULL DEFAULT now()
);
-- Content tables have fail-closed row-level restrictions. The eventual server
-- must SET LOCAL archive.user_id only from its validated principal, never input.
ALTER TABLE archive.document_vault ENABLE ROW LEVEL SECURITY;
ALTER TABLE archive.document_vault FORCE ROW LEVEL SECURITY;
CREATE POLICY own_payload ON archive.document_vault
 USING (user_id = nullif(current_setting('archive.user_id',true),'')::uuid)
 WITH CHECK (user_id = nullif(current_setting('archive.user_id',true),'')::uuid);
ALTER TABLE archive.attachment_manifest ENABLE ROW LEVEL SECURITY;
ALTER TABLE archive.attachment_manifest FORCE ROW LEVEL SECURITY;
CREATE POLICY own_attachments ON archive.attachment_manifest
 USING (user_id = nullif(current_setting('archive.user_id',true),'')::uuid)
 WITH CHECK (user_id = nullif(current_setting('archive.user_id',true),'')::uuid);
COMMIT;
