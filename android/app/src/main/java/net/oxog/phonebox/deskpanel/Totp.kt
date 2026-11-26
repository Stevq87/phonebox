package net.oxog.phonebox.deskpanel

import java.nio.ByteBuffer
import java.util.Locale
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec
import kotlin.math.pow

/** RFC 6238 TOTP (HMAC-SHA1). Secrets never leave this class as codes. */
object Totp {
    data class Account(
        val id: String,
        val label: String,
        val issuer: String?,
        val secret: String,
        val digits: Int = 6,
        val period: Int = 30,
    )

    data class View(
        val id: String,
        val label: String,
        val issuer: String?,
        val code: String,
        val digits: Int,
        val period: Int,
        val remaining: Int,
    )

    data class Code(val code: String, val remaining: Int)

    fun snapshot(accounts: List<Account>, unixSeconds: Long = System.currentTimeMillis() / 1000): List<View> =
        accounts.mapNotNull { a ->
            if (a.id.isBlank() || a.secret.isBlank()) return@mapNotNull null
            val c = code(a.secret, unixSeconds, a.digits, a.period) ?: return@mapNotNull null
            View(a.id, a.label.ifBlank { "Account" }, a.issuer, c.code, a.digits, a.period, c.remaining)
        }

    fun code(secret: String, unixSeconds: Long, digits: Int, period: Int): Code? {
        val d = if (digits in 6..8) digits else 6
        val p = if (period in 10..120) period else 30
        val key = decodeSecret(secret) ?: return null
        if (key.isEmpty()) return null
        val counter = unixSeconds / p
        var remaining = (p - unixSeconds % p).toInt()
        if (remaining == 0) remaining = p
        val msg = ByteBuffer.allocate(8).putLong(counter).array()
        val mac = Mac.getInstance("HmacSHA1")
        mac.init(SecretKeySpec(key, "HmacSHA1"))
        val hash = mac.doFinal(msg)
        val offset = hash[hash.size - 1].toInt() and 0x0f
        val binary = ((hash[offset].toInt() and 0x7f) shl 24) or
            ((hash[offset + 1].toInt() and 0xff) shl 16) or
            ((hash[offset + 2].toInt() and 0xff) shl 8) or
            (hash[offset + 3].toInt() and 0xff)
        val mod = 10.0.pow(d).toInt()
        val code = (binary % mod).toString().padStart(d, '0')
        return Code(code, remaining)
    }

    fun parseInput(raw: String?): Account? {
        if (raw.isNullOrBlank()) return null
        val s = raw.trim()
        return if (s.startsWith("otpauth://", ignoreCase = true)) parseUri(s) else {
            val secret = normalizeSecret(s)
            if (decodeSecret(secret) == null) null
            else Account(id = slug(secret.take(8)), label = "Account", issuer = null, secret = secret)
        }
    }

    fun parseUri(uri: String): Account? {
        val u = try { java.net.URI(uri) } catch (_: Exception) { return null }
        if (!u.scheme.equals("otpauth", ignoreCase = true)) return null
        if (!u.host.equals("totp", ignoreCase = true)) return null
        val qs = parseQuery(u.rawQuery ?: "")
        val secret = normalizeSecret(qs["secret"] ?: return null)
        if (decodeSecret(secret) == null) return null
        val issuer = qs["issuer"]?.trim()?.takeIf { it.isNotEmpty() }
        val digits = qs["digits"]?.toIntOrNull() ?: 6
        val period = qs["period"]?.toIntOrNull() ?: 30
        val label = java.net.URLDecoder.decode(u.path.trim('/'), Charsets.UTF_8)
        val colon = label.indexOf(':')
        val (iss, name) = if (colon > 0) {
            (issuer ?: label.substring(0, colon).trim()) to label.substring(colon + 1).trim()
        } else label.trim() to (label.trim().ifEmpty { "Account" })
        val finalIssuer = issuer ?: iss.takeIf { colon > 0 }
        val finalLabel = if (colon > 0) name else label.ifBlank { "Account" }
        return Account(id = slug((finalIssuer ?: "") + " " + finalLabel), label = finalLabel, issuer = finalIssuer, secret = secret, digits = digits, period = period)
    }

    fun normalizeSecret(s: String): String =
        s.filter { it != ' ' && it != '-' && it != '\t' && it != '\n' && it != '\r' }.uppercase(Locale.US)

    fun decodeSecret(secret: String): ByteArray? {
        val s = normalizeSecret(secret).trimEnd('=')
        if (s.isEmpty()) return null
        var bits = 0
        var acc = 0
        val bytes = ArrayList<Byte>(s.length * 5 / 8 + 1)
        for (c in s) {
            val v = value(c)
            if (v < 0) return null
            acc = (acc shl 5) or v
            bits += 5
            if (bits >= 8) {
                bits -= 8
                bytes.add(((acc shr bits) and 0xff).toByte())
            }
        }
        return if (bytes.isEmpty()) null else bytes.toByteArray()
    }

    private fun value(c: Char): Int = when (c) {
        in 'A'..'Z' -> c - 'A'
        in '2'..'7' -> c - '2' + 26
        in 'a'..'z' -> c - 'a'
        else -> -1
    }

    private fun parseQuery(query: String): Map<String, String> {
        val d = LinkedHashMap<String, String>()
        val q = if (query.startsWith('?')) query.substring(1) else query
        for (part in q.split('&')) {
            if (part.isEmpty()) continue
            val eq = part.indexOf('=')
            if (eq <= 0) continue
            val k = java.net.URLDecoder.decode(part.substring(0, eq), Charsets.UTF_8)
            val v = java.net.URLDecoder.decode(part.substring(eq + 1).replace('+', ' '), Charsets.UTF_8)
            d[k] = v
        }
        return d
    }

    fun slug(s: String): String {
        val t = s.lowercase(Locale.US).map { if (it.isLetterOrDigit()) it else '-' }.joinToString("")
            .trim('-').replace(Regex("-+"), "-")
        return t.ifEmpty { "account" }
    }
}
