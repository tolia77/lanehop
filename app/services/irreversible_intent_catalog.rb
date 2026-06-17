# frozen_string_literal: true

# IrreversibleIntentCatalog
# Single source-of-truth set of patterns that flag a command step as
# CATASTROPHIC — the ONLY command shapes that `CommandPolicy.evaluate` hard-denies.
# Backend uses these to annotate verdicts in `/policy-preview`; the frontend mirror
# at `recontrol_frontend/src/services/scenarios/irreversibleIntentCatalog.ts`
# (shipped in Plan 22.02) must remain in sync, asserted by a CI parity test
# mirroring the SAFETY-04 `command_policy_version_spec.rb` hash-snapshot pattern.
#
# Scope is deliberately CATASTROPHIC-ONLY: only truly unrecoverable, system-
# destroying command forms (recursive removal of system roots, raw writes to
# block devices, filesystem creation, find -delete, recursive 777 on system
# paths). Common destructive-but-reversible commands — plain `rm file`,
# `kill -9`, `chown -R`, `truncate`, `systemctl stop`, per-user `rm -rf
# ~/subdir` — are NOT hard-denied here; they route to operator confirmation
# (:needs_confirm) in CommandPolicy instead.
#
# These patterns are public security policy — they are deliberately exposed so
# operators can see exactly which command shapes will red-border in the
# pre-approve modal. T-22-03 (information disclosure) is `accept` per the
# threat register: opacity in safety surfaces is itself a trust failure.
#
# Pattern shape:
#   { id:         String,        # stable id mirrored to frontend catalog
#     regex:      Regexp,        # anchored match against the *binary* (basename) only
#     arg_match:  Regexp?,       # optional — at least one arg must match
#     arg2_match: Regexp?  }     # optional — at least one (possibly the same) arg must also match
#
# `arg_match` + `arg2_match` are evaluated with `args.any? { ... }` — they are
# commutative on the argv array, so `chmod -R 777 /etc` and `chmod 777 -R /etc`
# both flag (T-22-04 mitigation).
module IrreversibleIntentCatalog
  module_function

  PATTERNS = [
    # rm -r/-rf/-fr targeting a root-adjacent path. Plain `rm file` is NOT
    # irreversible-by-policy — it routes to operator confirmation. Top-level
    # system paths (/, /home, ~, $HOME) match only the literal/trailing-slash
    # form so per-user subdirs (e.g. /home/u/cache) do NOT trip; monolithic
    # system roots (/etc /var /usr /boot /root) match any subpath.
    { id: "rm_rf_root_adjacent",
      regex: /\Arm\z/,
      arg_match: /\A-rf\z|\A-fr\z|\A-r\z/,
      arg2_match: %r{\A(/|/home|~|\$HOME)/?\z|\A(/etc|/var|/usr|/boot|/root)(/|\z)} }.freeze,
    { id: "dd_of_dev",           regex: /\Add\z/,         arg_match: %r{\Aof=/dev/} }.freeze,
    { id: "mkfs",                regex: /\Amkfs(\..+)?\z/ }.freeze,
    { id: "find_delete",         regex: /\Afind\z/,        arg_match: /\A-delete\z/ }.freeze,
    { id: "chmod_777_recursive", regex: /\Achmod\z/,       arg_match: /\A-R\z/, arg2_match: /\A777\z/ }.freeze
  ].freeze

  IDS = PATTERNS.map { |p| p[:id] }.freeze

  # Returns true iff the (binary, args) shape matches one of the catalog
  # patterns. `binary` is matched as-is (no path stripping — callers are
  # expected to pass the basename, matching how `CommandPolicy.evaluate`
  # treats the binary kwarg).
  def irreversible?(binary:, args: [])
    bin_str = binary.to_s
    PATTERNS.any? do |pattern|
      next false unless pattern[:regex].match?(bin_str)
      next true  unless pattern[:arg_match]
      next false unless args.any? { |a| pattern[:arg_match].match?(a.to_s) }
      next true  unless pattern[:arg2_match]

      args.any? { |a| pattern[:arg2_match].match?(a.to_s) }
    end
  end

  # Frozen array of pattern :id strings, in the canonical order. Consumed by
  # Plan 22.02's CI parity assertion against the frontend mirror catalog.
  def ids
    IDS
  end
end
