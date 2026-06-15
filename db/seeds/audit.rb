# Idempotent audit seed for the isolated Phase 42.2 frontend audit stack.
#
# Baked-in credentials (deterministic, committed, non-secret):
#   email:    audit-admin@recontrol.local
#   password: AuditAdmin123!
#   role:     admin
#
# These credentials are safe to commit because this seed runs ONLY against
# the isolated audit DB (recontrol_backend_audit) brought up by
# docker-compose.audit.yml — a throwaway, local-only database with no
# production data (D-05 isolation rationale).
#
# The operator provides nothing and seeds nothing manually.
# Re-running this seed is safe — all operations use find_or_create_by!
# on natural keys and will not create duplicates.

# --- Admin user ---
# Plan is auto-assigned before_validation (default "free"); Plan.free must
# exist (loaded by db:seed before this file runs via the audit_init service).
admin = User.find_or_initialize_by(email: "audit-admin@recontrol.local")
unless admin.persisted?
  admin.username = "auditadmin"
  admin.password = "AuditAdmin123!"
  admin.password_confirmation = "AuditAdmin123!"
  admin.role = :admin
  admin.locale = "en"
  admin.save!
end

# --- Devices ---
# Device.find_or_create_by! bypasses the plan device_limit.
Device.find_or_create_by!(user: admin, name: "audit-active-device") do |d|
  d.status = "active"
end

Device.find_or_create_by!(user: admin, name: "audit-inactive-device") do |d|
  d.status = "inactive"
end

# --- Active subscription ---
# Use update! directly rather than the activate method, which requires a
# LiqPay token keyword arg that the audit seed cannot supply.
subscription = Subscription.find_or_create_by!(user: admin, plan: admin.plan)
subscription.update!(
  state: :active,
  period_start: 1.month.ago,
  period_end: 1.month.from_now,
)

puts "Audit seed complete: audit-admin@recontrol.local / AuditAdmin123!"
