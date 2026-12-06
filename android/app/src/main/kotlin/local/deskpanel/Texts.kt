package local.deskpanel

import android.content.Context
import android.content.res.Configuration
import java.util.Locale

/** Texts written in Kotlin follow the language chosen in the panel settings ("auto": the phone's own). */
object Texts {
    fun get(context: Context, id: Int, vararg args: Any): String {
        val language = Store(context).language
        if (language != "de" && language != "en") return context.getString(id, *args)
        val configuration = Configuration(context.resources.configuration)
        configuration.setLocale(Locale(language))
        return context.createConfigurationContext(configuration).getString(id, *args)
    }
}
