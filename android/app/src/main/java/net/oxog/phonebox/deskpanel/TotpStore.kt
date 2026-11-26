package net.oxog.phonebox.deskpanel

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Log
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * TOTP accounts encrypted with an AES-GCM key in the Android Keystore.
 * Ciphertext lives in the app's private files; the Keystore key never leaves the phone.
 */
class TotpStore(private val context: Context) {
    fun list(): List<Totp.Account> = read().toList()

    fun snapshot(): List<Totp.View> = Totp.snapshot(list())

    fun add(raw: String, label: String?): String? {
        val parsed = Totp.parseInput(raw) ?: return "Not a Base32 secret or otpauth://totp URI"
        val account = if (!label.isNullOrBlank()) parsed.copy(label = label.trim(), id = uniqueId(Totp.slug(label)))
            else parsed.copy(id = uniqueId(parsed.id))
        val next = list().toMutableList()
        next.add(account)
        write(next)
        return null
    }

    fun remove(id: String): Boolean {
        val current = list()
        val next = current.filter { it.id != id }
        if (next.size == current.size) return false
        write(next)
        return true
    }

    private fun uniqueId(base: String): String {
        val ids = list().map { it.id }.toHashSet()
        var id = base.ifEmpty { "account" }
        var i = 2
        while (!ids.add(id)) {
            id = "$base-$i"
            i++
        }
        return id
    }

    private fun read(): List<Totp.Account> {
        val file = File(context.filesDir, FILE)
        if (!file.exists()) return emptyList()
        return try {
            val blob = file.readBytes()
            if (blob.size < 13) return emptyList()
            val iv = blob.copyOfRange(0, 12)
            val cipherBytes = blob.copyOfRange(12, blob.size)
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, iv))
            val json = String(cipher.doFinal(cipherBytes), Charsets.UTF_8)
            parseAccounts(JSONArray(json))
        } catch (e: Exception) {
            Log.e("PhoneBox", "TOTP store read failed", e)
            emptyList()
        }
    }

    private fun write(accounts: List<Totp.Account>) {
        val arr = JSONArray()
        for (a in accounts) {
            arr.put(JSONObject()
                .put("id", a.id)
                .put("label", a.label)
                .put("issuer", a.issuer ?: JSONObject.NULL)
                .put("secret", a.secret)
                .put("digits", a.digits)
                .put("period", a.period))
        }
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, key())
        val iv = cipher.iv
        val encrypted = cipher.doFinal(arr.toString().toByteArray(Charsets.UTF_8))
        val out = ByteArray(iv.size + encrypted.size)
        System.arraycopy(iv, 0, out, 0, iv.size)
        System.arraycopy(encrypted, 0, out, iv.size, encrypted.size)
        val file = File(context.filesDir, FILE)
        val tmp = File(context.filesDir, "$FILE.tmp")
        tmp.writeBytes(out)
        if (!tmp.renameTo(file)) {
            file.writeBytes(out)
            tmp.delete()
        }
    }

    private fun parseAccounts(arr: JSONArray): List<Totp.Account> {
        val list = ArrayList<Totp.Account>(arr.length())
        for (i in 0 until arr.length()) {
            val o = arr.optJSONObject(i) ?: continue
            val secret = o.optString("secret")
            val id = o.optString("id")
            if (secret.isBlank() || id.isBlank()) continue
            val issuer = if (o.isNull("issuer")) null else o.optString("issuer").takeIf { it.isNotEmpty() }
            list.add(
                Totp.Account(
                    id = id,
                    label = o.optString("label").ifBlank { "Account" },
                    issuer = issuer,
                    secret = secret,
                    digits = o.optInt("digits", 6),
                    period = o.optInt("period", 30),
                )
            )
        }
        return list
    }

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        gen.init(
            KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build()
        )
        return gen.generateKey()
    }

    companion object {
        private const val ANDROID_KEYSTORE = "AndroidKeyStore"
        private const val ALIAS = "phonebox.totp.aes"
        private const val FILE = "totp.enc"
        private const val TRANSFORMATION = "AES/GCM/NoPadding"
    }
}
