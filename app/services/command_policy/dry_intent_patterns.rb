# frozen_string_literal: true

# CommandPolicy::DryIntentPatterns
# -------------------------------
# Plan 23-04 (AI-05). Draft-time amber-warning regex catalog for the
# AI scenario-drafts orchestration. SEPARATE module with SEPARATE storage
# per D-02 / D-11 — no namespace, constant, or method re-use with the
# run-time red-border catalog at `app/services/irreversible_intent_catalog.rb`.
#
# Semantic distinction (locked in by D-02 / D-11):
#   - The run-time catalog (red-borders inside PolicyPreviewModal, POLICY-03)
#     is a hard gate at execute time.
#   - DryIntentPatterns fires amber ⚠ badges at *draft time only* inside
#     DraftReviewModal (AI-05). Non-blocking — operator can still Accept.
#
# Per D-11 the amber annotations are *discarded* after [Accept and save];
# the saved scenario then gets independently re-classified at run time
# against the run-time catalog. The two catalogs share *some* patterns
# (find_delete, dd_of_dev, mkfs, chmod_777_recursive) but DO NOT share
# storage, imports, or module ancestry.
#
# Pattern shape (same {id, regex, arg_match?, arg2_match?} schema as the
# run-time catalog, for symmetry — but no shared constant):
#   { id:         String,        # stable id mirrored to frontend locales
#     regex:      Regexp,        # anchored \A...\z; tested against basename and full binary
#     arg_match:  Regexp?,       # optional — at least one arg must match
#     arg2_match: Regexp?  }     # optional — at least one (possibly the same) arg must also match
#
# `arg_match` + `arg2_match` are evaluated commutatively via `args.any? { ... }`
# (T-22-04 mitigation — the same defensive shape the run-time catalog uses).
#
# Threat-model notes:
#   - All regexes are \A...\z anchored (no nested quantifiers) — ReDoS-safe
#     (T-23-14 mitigation). Args are also capped by SCENARIO_DRAFT_SCHEMA
#     (args ≤ 1024 chars, ≤ 32 items per step).
#   - The id strings are LOAD-BEARING — the frontend locale catalog under
#     `scenarios.ai.dry_intent.<id>` references them verbatim. Any new
#     id requires a coordinated EN+UK locale addition (Plan 23-07) and
#     will trigger the locale parity test until done.
module CommandPolicy
  module DryIntentPatterns
    module_function

    PATTERNS = [
      # find ... -delete — mass deletion via the find walker.
      { id: "find_delete",
        regex: /\Afind\z/,
        arg_match: /\A-delete\z/ }.freeze,

      # dd of=/dev/<anything> — writes raw bytes to a block device.
      { id: "dd_of_dev",
        regex: /\Add\z/,
        arg_match: %r{\Aof=/dev/} }.freeze,

      # chmod -R 777 (or 0777) — wide recursive permissions.
      # Edge: model can emit `0777` or `777`; `/\A0?777\z/` catches both.
      { id: "chmod_777_recursive",
        regex: /\Achmod\z/,
        arg_match: /\A-R\z/,
        arg2_match: /\A0?777\z/ }.freeze,

      # mkfs[.<fs>] — filesystem creation. Bare `mkfs` and `mkfs.ext4`,
      # `mkfs.xfs`, `mkfs.btrfs`, etc.
      { id: "mkfs",
        regex: /\Amkfs(\..+)?\z/ }.freeze,

      # truncate -s 0 / --size=0 against a root-adjacent system path.
      # Matches when `-s` (followed by `0`) or `--size=0` is present AND
      # a system-path argument is among args.
      { id: "truncate_zero",
        regex: /\Atruncate\z/,
        arg_match: /\A-s\z|\A--size=0\z/,
        arg2_match: %r{\A/(etc|var|boot|usr|root|home)(/|\z)} }.freeze,

      # Output redirection > /<system-path> — defense-in-depth. The eval
      # boundary at CommandPolicy.evaluate already denies `>` via
      # FORBIDDEN_META_PATTERN (`command_policy.rb:35`), so any such step
      # would 422 with `draft_unsafe` before this catalog runs. Kept here
      # for the case where strict-mode "lies" and a literal `>` slips
      # through (per RESEARCH.md Pattern 3 edge-case at line 563).
      { id: "redirect_to_system",
        regex: %r{\A>\z|\A>/(etc|var|boot|usr|root)(/|\z)} }.freeze,

      # rm -rf <root-adjacent> — recursive delete on a system path.
      # Two-class disposition per plan must-haves:
      #   - Top-level system paths (/, /home, ~, $HOME): match ONLY the
      #     literal or trailing-slash form. `/home/build/cache` MUST NOT
      #     trip (false-positive control). Per-user subdirs of /home are
      #     legitimate operator targets (build caches, log roots).
      #   - Monolithic system paths (/etc, /var, /usr, /boot, /root):
      #     match the path OR any subdir (anything under /etc is config).
      # NOTE: This regex deliberately deviates from RESEARCH.md Pattern 3
      # line 517 (which uses a single (/|\z) suffix that incorrectly trips
      # on /home/build/cache). The plan's <action> verbatim-copied that
      # regex but the plan's must_haves explicitly require the false-
      # positive control to pass — applied as Rule 1 auto-fix at execute
      # time.
      { id: "rm_rf_root_adjacent",
        regex: /\Arm\z/,
        arg_match: /\A-rf\z|\A-fr\z|\A-r\z/,
        arg2_match: %r{\A(/|/home|~|\$HOME)/?\z|\A(/etc|/var|/usr|/boot|/root)(/|\z)} }.freeze
    ].freeze

    IDS = PATTERNS.map { |p| p[:id] }.freeze

    # Returns nil OR { pattern: "<id>", message_key: "scenarios.ai.dry_intent.<id>" }
    # The frontend localizes via message_key (no round-trip required).
    # Hash uses symbol keys; serialization to JSON at the controller boundary
    # converts them to string keys per Rails default behavior — consistent
    # with how CommandPolicy::Verdict (a Struct) renders.
    def check(binary:, args: [])
      bin_str = binary.to_s
      bare    = bin_str.split(%r{[/\\]}).last.to_s
      args    = Array(args).map(&:to_s)

      PATTERNS.find do |pattern|
        next false unless pattern[:regex].match?(bare) || pattern[:regex].match?(bin_str)
        next true  unless pattern[:arg_match]
        next false unless args.any? { |a| pattern[:arg_match].match?(a) }
        next true  unless pattern[:arg2_match]

        args.any? { |a| pattern[:arg2_match].match?(a) }
      end&.then { |p| { pattern: p[:id], message_key: "scenarios.ai.dry_intent.#{p[:id]}" } }
    end
  end
end
