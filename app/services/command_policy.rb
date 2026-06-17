# frozen_string_literal: true

require_relative "command_policy/dry_intent_patterns"
require_relative "command_policy/irreversible_scanner"

# CommandPolicy
# D-01..D-04 (Phase 19). Middleware between AiTools::Base#validate and #dispatch.
# Classifies a `run_command` invocation as :allow / :needs_confirm / :deny.
#
# Stateless module_function service. Single entry point:
#   CommandPolicy.evaluate(binary:, args:, cwd:, device:) #=> Verdict
#
# Verdict struct fields:
#   - decision        :: :allow | :needs_confirm | :deny
#   - reason          :: Symbol
#   - resolved_binary :: String (nil on :deny)
#
# v2.0.0: safety model changed from syntactic allow-list + metacharacter
# blocklist to intent-based. The ONLY hard deny is IrreversibleScanner.
# Pipes/redirects are no longer blocked at the policy level; operator
# confirmation is the gate for anything non-trivially read-only.
#
# Plan 23-04 also adds the draft-time helper:
#   CommandPolicy.dry_intent_check(step) #=> nil | { pattern:, message_key: }
# which delegates to CommandPolicy::DryIntentPatterns (separate catalog,
# separate storage per D-02 / D-11).
module CommandPolicy
  module_function

  # Bumped whenever the safety model changes.
  # Snapshot test in spec/services/command_policy_version_spec.rb is updated
  # in a subsequent task.
  VERSION = "v2.0.0"

  Verdict = Struct.new(:decision, :reason, :resolved_binary, keyword_init: true)

  # SAFETY-01: read-only allow-list. Platform-agnostic; resolved to absolute
  # paths via BINARY_PATHS below. Order is alphabetical for diff-friendliness.
  # NOTE: no longer surfaced to the live agent — the prompt deliberately hides
  # the auto-approve set. Retained as the documented read-only baseline and as
  # an input to the command_policy version snapshot.
  ALLOW_LIST = %w[
    cat df du env file find free grep head id
    ls ps pwd stat tail top uname uptime wc which whoami
  ].freeze

  # ADVISORY ONLY (UX, not a gate): a single command whose binary is in this
  # set runs in the live AI agent without a confirmation prompt. Membership
  # never blocks anything — non-members are confirmed, not denied.
  READ_ONLY = %w[
    cat df du env file find free grep head id ls ps pwd stat tail top uname
    uptime wc which whoami
    findstr hostname systeminfo tasklist where
  ].freeze

  # SAFETY-06 / D-04: per-platform absolute-path map. Backend rejects with
  # reason :unknown_binary if the requested binary is not in the map for
  # the device's platform. The resolved path replaces args[:binary] before
  # dispatch.
  BINARY_PATHS = {
    "linux" => {
      # SAFETY-01 allow-list (read-only).
      "cat"      => "/usr/bin/cat",
      "df"       => "/usr/bin/df",
      "du"       => "/usr/bin/du",
      "env"      => "/usr/bin/env",
      "file"     => "/usr/bin/file",
      "find"     => "/usr/bin/find",
      "free"     => "/usr/bin/free",
      "grep"     => "/usr/bin/grep",
      "head"     => "/usr/bin/head",
      "id"       => "/usr/bin/id",
      "ls"       => "/usr/bin/ls",
      "ps"       => "/usr/bin/ps",
      "pwd"      => "/usr/bin/pwd",
      "stat"     => "/usr/bin/stat",
      "tail"     => "/usr/bin/tail",
      "top"      => "/usr/bin/top",
      "uname"    => "/usr/bin/uname",
      "uptime"   => "/usr/bin/uptime",
      "wc"       => "/usr/bin/wc",
      "which"    => "/usr/bin/which",
      "whoami"   => "/usr/bin/whoami",
      # Statefully-mutating common tools. Kept in the pathmap so they resolve
      # under the strict-PATH guarantee instead of falling through to runtime
      # path resolution; like everything non-read-only they route to operator
      # confirmation.
      "chmod"    => "/usr/bin/chmod",
      "chown"    => "/usr/bin/chown",
      "dd"       => "/usr/bin/dd",
      "kill"     => "/usr/bin/kill",
      "mkfs"     => "/usr/bin/mkfs",
      "mount"    => "/usr/bin/mount",
      "mv"       => "/usr/bin/mv",
      "passwd"   => "/usr/bin/passwd",
      "reboot"   => "/usr/bin/reboot",
      "rm"       => "/usr/bin/rm",
      "shutdown" => "/usr/bin/shutdown",
      "su"       => "/usr/bin/su",
      "sudo"     => "/usr/bin/sudo",
      "useradd"  => "/usr/bin/useradd",
      "usermod"  => "/usr/bin/usermod"
    }.freeze,
    "windows" => {
      # Read-only Windows analogues. CMD builtins (type/set/ver) are excluded
      # because they are not standalone executables for direct execve.
      "findstr"    => 'C:\\Windows\\System32\\findstr.exe',
      "hostname"   => 'C:\\Windows\\System32\\hostname.exe',
      "systeminfo" => 'C:\\Windows\\System32\\systeminfo.exe',
      "tasklist"   => 'C:\\Windows\\System32\\tasklist.exe',
      "where"      => 'C:\\Windows\\System32\\where.exe',
      "whoami"     => 'C:\\Windows\\System32\\whoami.exe'
    }.freeze
  }.freeze

  # Public entry point — v2.0.0 intent-based model.
  # Order of checks:
  #   1. Empty binary                                        → :deny / :empty_binary
  #   2. IrreversibleScanner.dangerous? (full pipeline)     → :deny / :irreversible
  #   3. Non-compound AND bare name in READ_ONLY             → :allow / :read_only
  #   4. Everything else                                     → :needs_confirm / :operator_review
  #
  # Pipes/redirects are NOT blocked here. A pipeline that contains an
  # irreversible segment is caught by check 2; a harmless pipe just routes
  # to operator confirmation (check 4). The operator confirmation UI is the
  # trust gate, not this method.
  def evaluate(binary:, args:, cwd:, device: nil)
    bare = binary.to_s.split(%r{[/\\]}).last.to_s
    return Verdict.new(decision: :deny, reason: :empty_binary, resolved_binary: nil) if bare.empty?

    if IrreversibleScanner.dangerous?(binary: binary, args: args)
      return Verdict.new(decision: :deny, reason: :irreversible, resolved_binary: nil)
    end

    compound = IrreversibleScanner.compound?(binary: binary, args: args)
    if !compound && READ_ONLY.include?(bare)
      return Verdict.new(decision: :allow, reason: :read_only, resolved_binary: bare)
    end

    Verdict.new(decision: :needs_confirm, reason: :operator_review, resolved_binary: bare)
  end

  # Plan 23-04 (AI-05). Draft-time amber-warning helper used by
  # Scenarios::DraftsController#create AFTER `evaluate` returns :allow or
  # :needs_confirm (:deny steps already 422 before this code runs). Accepts
  # either string-keyed or symbol-keyed step hashes (controller pulls from
  # parsed JSON, save-time path uses symbol keys) and delegates to the
  # separately-stored DryIntentPatterns catalog (D-02 / D-11).
  #
  # Returns nil OR { pattern: "<id>", message_key: "scenarios.ai.dry_intent.<id>" }.
  def dry_intent_check(step)
    s = step.is_a?(Hash) ? step.deep_symbolize_keys : {}
    DryIntentPatterns.check(binary: s[:binary], args: s[:args])
  end

  # Boot-time fail-closed forensics check. Logs missing paths; does NOT raise.
  # Skips paths for non-host platforms.
  def warn_missing_paths!
    BINARY_PATHS.each do |platform, mapping|
      next if platform == "windows" && !RUBY_PLATFORM.include?("mswin") && !RUBY_PLATFORM.include?("mingw")
      next if platform == "linux" && !RUBY_PLATFORM.include?("linux")

      mapping.each do |bare_name, abs_path|
        Rails.logger.warn "[CommandPolicy] missing binary on #{platform}: #{bare_name} -> #{abs_path}" unless File.exist?(abs_path)
      end
    end
  end
end
