/**
 * Committed deterministic audit credentials for the isolated audit DB.
 *
 * These are non-secret fixtures baked into the audit seed
 * (backend/db/seeds/audit.rb). They grant access only to the
 * isolated local audit stack (backend_audit) — never dev/prod.
 *
 * email:    audit-admin@audit.local
 * password: AuditAdmin123!
 * role:     admin
 */
export const AUDIT_EMAIL = "audit-admin@audit.local";
export const AUDIT_PASSWORD = "AuditAdmin123!";
