package com.tinyfish.jeekphoto.data

import java.io.File
import java.util.Locale

/**
 * Syncthing-compatible `.stignore` parser and matcher for Android sync folders.
 * Mirrors `JeekTools.Sync.StIgnoreMatcher`:
 * - Blank lines and `//` comments
 * - `#include relative/path` directives (root-confined, cycle-safe)
 * - Leading flags in any order: `!` (negation), `(?i)` (case-insensitive), `(?d)` (deletable)
 * - Leading `/` (root-anchored), trailing `/` (directory match), `*`, `**`, `?`, `[...]`
 * - First-match-wins top-to-bottom evaluation
 * Plus built-in ignore rules for sync metadata, temp files, and OS/Android junk.
 */
internal class StIgnoreMatcher private constructor(
    private val rules: List<Rule>,
) {
    private data class Rule(
        val regex: Regex,
        val negated: Boolean,
        val deletable: Boolean,
        val directoryOnly: Boolean,
        val anchored: Boolean,
    )

    fun isIgnored(relativePath: String, isDirectory: Boolean = false): Boolean {
        val normalized = normalizeRelativePath(relativePath)
        if (normalized.isEmpty() || isBuiltInIgnoredPath(normalized)) return true
        if (rules.isEmpty()) return false

        for (rule in rules) {
            if (matchesRule(rule, normalized, isDirectory)) {
                return !rule.negated
            }
        }
        return false
    }

    private fun matchesRule(rule: Rule, normalizedPath: String, isDirectory: Boolean): Boolean {
        if (rule.directoryOnly) {
            if (isDirectory && matchesPath(rule, normalizedPath)) return true
            var slash = normalizedPath.indexOf('/')
            while (slash > 0) {
                if (matchesPath(rule, normalizedPath.substring(0, slash))) return true
                slash = normalizedPath.indexOf('/', slash + 1)
            }
            return false
        }

        if (matchesPath(rule, normalizedPath)) return true
        var slash = normalizedPath.indexOf('/')
        while (slash > 0) {
            if (matchesPath(rule, normalizedPath.substring(0, slash))) return true
            slash = normalizedPath.indexOf('/', slash + 1)
        }
        return false
    }

    private fun matchesPath(rule: Rule, candidate: String): Boolean {
        if (rule.regex.matches(candidate)) return true
        if (!rule.anchored) {
            var slash = candidate.indexOf('/')
            while (slash >= 0 && slash + 1 < candidate.length) {
                if (rule.regex.matches(candidate.substring(slash + 1))) return true
                slash = candidate.indexOf('/', slash + 1)
            }
        }
        return false
    }

    companion object {
        const val IGNORE_FILE_NAME = ".stignore"
        val EMPTY = StIgnoreMatcher(emptyList())

        fun loadFromDirectory(rootDirectory: File?, defaultCaseInsensitive: Boolean = true): StIgnoreMatcher {
            if (rootDirectory == null || !rootDirectory.isDirectory) return EMPTY
            val stIgnore = File(rootDirectory, IGNORE_FILE_NAME)
            if (!stIgnore.isFile || !stIgnore.canRead()) return EMPTY
            val canonicalRoot = runCatching { rootDirectory.canonicalFile }.getOrElse { rootDirectory }
            val visited = HashSet<String>()
            val rules = ArrayList<Rule>()
            loadFileRecursive(canonicalRoot, stIgnore, defaultCaseInsensitive, rules, visited, depth = 0)
            return StIgnoreMatcher(rules)
        }

        fun parseLines(lines: Iterable<String>, defaultCaseInsensitive: Boolean = true): StIgnoreMatcher {
            val rules = ArrayList<Rule>()
            for (raw in lines) {
                parseRule(raw, defaultCaseInsensitive)?.let { rules += it }
            }
            return StIgnoreMatcher(rules)
        }

        fun normalizeRelativePath(path: String): String =
            path.replace('\\', '/').trim().trimStart('/')

        fun isBuiltInIgnoredSegment(segment: String): Boolean {
            if (segment.isEmpty()) return true
            val lower = segment.lowercase(Locale.ROOT)
            if (lower == ".stfolder" ||
                lower == ".stignore" ||
                lower == ".stversions" ||
                lower == "thumbs.db" ||
                lower == "desktop.ini" ||
                lower == ".ds_store" ||
                lower == ".nomedia" ||
                lower == "system volume information" ||
                lower == "\$recycle.bin"
            ) {
                return true
            }
            return lower.startsWith("~syncthing~") ||
                lower.startsWith(".syncthing.") ||
                lower.startsWith(".jeek-sync-") ||
                lower.startsWith(".jeekphoto-sync-") ||
                lower.startsWith(".trashed-") ||
                segment.startsWith(".")
        }

        fun isBuiltInIgnoredPath(relativePath: String): Boolean {
            val normalized = normalizeRelativePath(relativePath)
            if (normalized.isEmpty()) return true
            var start = 0
            while (start < normalized.length) {
                val slash = normalized.indexOf('/', start)
                val seg = if (slash < 0) normalized.substring(start) else normalized.substring(start, slash)
                if (isBuiltInIgnoredSegment(seg)) return true
                if (slash < 0) break
                start = slash + 1
            }
            return false
        }

        private fun loadFileRecursive(
            canonicalRoot: File,
            file: File,
            defaultCaseInsensitive: Boolean,
            rules: MutableList<Rule>,
            visited: MutableSet<String>,
            depth: Int,
        ) {
            if (depth > 16) return
            val canonical = runCatching { file.canonicalFile }.getOrNull() ?: return
            val rootPath = canonicalRoot.path.trimEnd(File.separatorChar) + File.separatorChar
            if (!canonical.path.startsWith(rootPath, ignoreCase = true)) return
            if (!visited.add(canonical.path.lowercase(Locale.ROOT))) return
            if (!canonical.isFile || !canonical.canRead()) return

            val lines = runCatching { canonical.readLines(Charsets.UTF_8) }.getOrNull() ?: return
            val baseDir = canonical.parentFile ?: canonicalRoot
            for (raw in lines) {
                val trimmed = raw.trim()
                if (trimmed.startsWith("#include ", ignoreCase = true)) {
                    val includeRel = trimmed.substring("#include ".length).trim()
                    if (includeRel.isNotEmpty()) {
                        loadFileRecursive(canonicalRoot, File(baseDir, includeRel), defaultCaseInsensitive, rules, visited, depth + 1)
                    }
                    continue
                }
                parseRule(raw, defaultCaseInsensitive)?.let { rules += it }
            }
        }

        private fun parseRule(rawLine: String, defaultCaseInsensitive: Boolean): Rule? {
            var line = rawLine.trim()
            if (line.isEmpty() || line.startsWith("//")) return null

            var negated = false
            var caseInsensitive = defaultCaseInsensitive
            var deletable = false

            while (line.isNotEmpty()) {
                when {
                    line.startsWith("!") -> {
                        negated = !negated
                        line = line.substring(1)
                    }
                    line.startsWith("(?i)") -> {
                        caseInsensitive = true
                        line = line.substring(4)
                    }
                    line.startsWith("(?d)") -> {
                        deletable = true
                        line = line.substring(4)
                    }
                    else -> break
                }
            }

            line = line.replace('\\', '/')
            if (line.isEmpty()) return null

            val anchored = line.startsWith('/')
            if (anchored) line = line.trimStart('/')

            val directoryOnly = line.endsWith('/')
            if (directoryOnly) line = line.trimEnd('/')

            if (line.isEmpty()) return null

            val pattern = globToRegex(line)
            val options = if (caseInsensitive) setOf(RegexOption.IGNORE_CASE) else emptySet()
            return runCatching {
                Rule(Regex(pattern, options), negated, deletable, directoryOnly, anchored)
            }.getOrNull()
        }

        private fun globToRegex(glob: String): String {
            val sb = StringBuilder(glob.length * 2 + 4)
            sb.append('^')
            var i = 0
            while (i < glob.length) {
                val ch = glob[i]
                when (ch) {
                    '*' -> {
                        if (i + 1 < glob.length && glob[i + 1] == '*') {
                            if (i + 2 < glob.length && glob[i + 2] == '/') {
                                sb.append("(?:.*/)?")
                                i += 3
                                continue
                            } else {
                                sb.append(".*")
                                i += 2
                                continue
                            }
                        } else {
                            sb.append("[^/]*")
                        }
                    }
                    '?' -> sb.append("[^/]")
                    '[' -> {
                        val close = glob.indexOf(']', i + 1)
                        if (close > i + 1) {
                            val content = glob.substring(i + 1, close)
                            sb.append('[')
                            if (content.startsWith('!')) {
                                sb.append('^').append(content.substring(1))
                            } else {
                                sb.append(content)
                            }
                            sb.append(']')
                            i = close + 1
                            continue
                        } else {
                            sb.append("\\[")
                        }
                    }
                    else -> sb.append(Regex.escape(ch.toString()))
                }
                i++
            }
            sb.append('$')
            return sb.toString()
        }
    }
}
