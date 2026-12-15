package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

class TotpTest {
    // RFC 6238 Appendix B / RFC 4226 secret: ASCII "12345678901234567890"
    private val rfcSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"

    @Test
    fun rfc6238HmacSha1EightDigits() {
        assertEquals("94287082", Totp.code(rfcSecret, 59, 8, 30)!!.code)
        assertEquals("07081804", Totp.code(rfcSecret, 1_111_111_109, 8, 30)!!.code)
        assertEquals("14050471", Totp.code(rfcSecret, 1_111_111_111, 8, 30)!!.code)
        assertEquals("89005924", Totp.code(rfcSecret, 1_234_567_890, 8, 30)!!.code)
        assertEquals("69279037", Totp.code(rfcSecret, 2_000_000_000, 8, 30)!!.code)
        assertEquals("65353130", Totp.code(rfcSecret, 20_000_000_000L, 8, 30)!!.code)
    }

    @Test
    fun remainingSecondsWrapsAtPeriodBoundary() {
        val at59 = Totp.code(rfcSecret, 59, 8, 30)!!
        assertEquals(1, at59.remaining)
        val at60 = Totp.code(rfcSecret, 60, 8, 30)!!
        assertEquals(30, at60.remaining)
    }

    @Test
    fun parseOtpauthUri() {
        val a = Totp.parseInput("otpauth://totp/GitHub:stev?secret=JBSWY3DPEHPK3PXP&issuer=GitHub")
        assertNotNull(a)
        assertEquals("GitHub", a!!.issuer)
        assertEquals("stev", a.label)
        assertEquals("JBSWY3DPEHPK3PXP", a.secret)
    }

    @Test
    fun parseBase32Secret() {
        val a = Totp.parseInput("jbswy3dpehpk3pxp")
        assertNotNull(a)
        assertEquals("JBSWY3DPEHPK3PXP", a!!.secret)
    }

    @Test
    fun rejectGarbage() {
        assertNull(Totp.parseInput("not a secret!!!"))
        assertNull(Totp.parseInput("otpauth://hotp/counter?secret=JBSWY3DPEHPK3PXP"))
        assertNull(Totp.code("????", 0, 6, 30))
    }

    @Test
    fun snapshotOmitsBrokenAccounts() {
        val views = Totp.snapshot(
            listOf(
                Totp.Account("ok", "GitHub", "GitHub", "JBSWY3DPEHPK3PXP"),
                Totp.Account("", "No id", null, "JBSWY3DPEHPK3PXP"),
                Totp.Account("bad", "Bad", null, "not!!!valid"),
            ),
            unixSeconds = 59,
        )
        assertEquals(1, views.size)
        assertEquals("ok", views[0].id)
        assertEquals(6, views[0].code.length)
    }
}
