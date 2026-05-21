# frozen_string_literal: true

require_relative "command_policy/dry_intent_patterns"

# CommandPolicy
# -------------
# D-01..D-04 (Phase 19). Middleware between AiTools::Base#validate and #dispatch.
# Classifies a `run_command` invocation as :allow / :needs_confirm / :deny.
#
# Stateless module_function service. Single entry point:
#   CommandPolicy.evaluate(binary:, args:, cwd:, device:) #=> Verdict
#
# Verdict struct fields:
#   - decision        :: :allow | :needs_confirm | :deny
#   - reason          :: Symbol
#   - resolved_binary :: String absolute path (nil on :deny)
#
# Plan 23-04 also adds the draft-time helper:
#   CommandPolicy.dry_intent_check(step) #=> nil | { pattern:, message_key: }
# which delegates to CommandPolicy::DryIntentPatterns (separate catalog,
# separate storage per D-02 / D-11). VERSION is NOT bumped — SAFETY-04's
# command_policy_snapshot.txt covers ALLOW_LIST / BINARY_PATHS /
# FORBIDDEN_META_PATTERN only; the new draft-time catalog is outside the
# snapshot scope.
module CommandPolicy
  module_function

  # SAFETY-04: bumped whenever ALLOW_LIST / BINARY_PATHS / FORBIDDEN_META_PATTERN
  # changes. Snapshot test in spec/services/command_policy_version_spec.rb
  # asserts the SHA-256 hash of these inputs matches command_policy_snapshot.txt.
  VERSION = "v1.5.0"

  Verdict = Struct.new(:decision, :reason, :resolved_binary, keyword_init: true)

  # SAFETY-01: read-only allow-list. Platform-agnostic; resolved to absolute
  # paths via BINARY_PATHS below. Order is alphabetical for diff-friendliness.
  ALLOW_LIST = %w[
    cat df du env file find free grep head id
    ls ps pwd stat tail top uname uptime wc which whoami
  ].freeze

  # SAFETY-03: single shared metacharacter rejection regex. Referenced from
  # ScenariosController#create/update save-time evaluate (Phase 21) and the
  # AI draft sanitiser (Phase 23). NEVER duplicate this regex anywhere else.
  FORBIDDEN_META_PATTERN = /[|&;`<>]|\$\(|&&|\|\|/.freeze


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
      # Statefully-mutating common tools. They were previously on a separate
      # DENY_LIST; that classification was dropped because the resulting policy
      # decision (:needs_confirm) was identical to :outside_list. Keep them in
      # the pathmap so they resolve under the strict-PATH guarantee instead of
      # falling through to runtime path resolution.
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

  # Public entry point.
  # Order of checks (locked; do NOT reorder):
  #   1. Metacharacter rejection (binary or any arg)         → :deny / :metacharacter
  #   2. Path-shadow rejection (slash that is not canonical) → :deny / :path_shadow
  #   3. Pathmap lookup (per device.platform_name):
  #        hit + on ALLOW_LIST (linux)                       → :allow / :allowlisted
  #        hit + NOT on allow-list                           → :needs_confirm / :outside_list
  #        miss → runtime resolve under standard bin dirs    → :needs_confirm / :unverified
  #        miss + no runtime resolution                      → :deny / :unknown_binary
  #
  # The previous DENY_LIST was collapsed into :outside_list because the policy
  # decision was identical (:needs_confirm); the frontend differentiation is
  # now carried by `reason` (:outside_list vs :unverified), not by a separate
  # static classification.
  def evaluate(binary:, args:, cwd:, device: nil)
    [binary, *Array(args)].each do |str|
      next unless str.is_a?(String)
      return Verdict.new(decision: :deny, reason: :metacharacter, resolved_binary: nil) if str.match?(FORBIDDEN_META_PATTERN)
    end

    if device.nil?
      # D-11: platform-agnostic save-time mode. Skip per-platform path resolution
      # and never return :unknown_binary; allow-list classification is by bare
      # name only. Used by Scenario#before_save (no device_id is known until
      # the scenario is run on a specific device).
      bare_name = binary.to_s.split(/[\/\\]/).last
      return Verdict.new(decision: :deny, reason: :path_shadow, resolved_binary: nil) if binary.to_s != bare_name && !binary.to_s.empty?
      return Verdict.new(decision: :allow, reason: :allowlisted, resolved_binary: bare_name) if ALLOW_LIST.include?(bare_name)
      return Verdict.new(decision: :needs_confirm, reason: :outside_list, resolved_binary: bare_name) if bare_name && !bare_name.empty?
      return Verdict.new(decision: :deny, reason: :unknown_binary, resolved_binary: nil)
    end

    # Canonical platform_name is lowercase ("linux" / "windows"). Desktop
    # clients send the lowercase form via *SystemInfoService.GetPlatformName;
    # device rows are kept in that form via the auth controller's update. Any
    # other casing is a bug at the source and rejected here.
    platform = device.platform_name.to_s
    pathmap = BINARY_PATHS[platform] || {}

    if binary.include?("/") || binary.include?("\\")
      return Verdict.new(decision: :deny, reason: :path_shadow, resolved_binary: nil) unless pathmap.value?(binary)

      bare_name = pathmap.invert[binary]
    else
      bare_name = binary
    end

    resolved = pathmap[bare_name]
    if resolved
      linux_platform = platform == "linux"
      return Verdict.new(decision: :allow, reason: :allowlisted, resolved_binary: resolved) if linux_platform && ALLOW_LIST.include?(bare_name)
      return Verdict.new(decision: :needs_confirm, reason: :outside_list, resolved_binary: resolved)
    end

    # Pathmap miss: route through operator confirmation as :unverified instead
    # of hard-denying. We don't resolve to an absolute path here -- the backend
    # container has a different filesystem than the desktop, so scanning bin
    # dirs locally would falsely reject binaries that exist on the operator's
    # machine. Pass the bare name through; the desktop's Process.Start with
    # UseShellExecute=false uses $PATH to resolve, and operator confirmation
    # is the actual trust gate. This trades the SAFETY-06 absolute-path
    # guarantee for usability of the documented Allow/Deny escape hatch --
    # the operator visually approves the binary name before execution.
    return Verdict.new(decision: :needs_confirm, reason: :unverified, resolved_binary: bare_name) if bare_name && !bare_name.empty?

    Verdict.new(decision: :deny, reason: :unknown_binary, resolved_binary: nil)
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
