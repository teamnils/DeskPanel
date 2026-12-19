package local.deskpanel.core

import org.json.JSONArray
import org.json.JSONObject

/**
 * The plugin views on the panel right now. The PC keeps this per connection, so it has to be said again after
 * every login, or live data stops at the first reconnect.
 */
class ViewState {
    private var widgets = emptyList<String>()
    private var page = ""

    @Synchronized fun widgets(ids: List<String>) {
        widgets = ids.toList()
    }

    /** The open plugin page, "" for none. */
    @Synchronized fun page(id: String) {
        page = id
    }

    @Synchronized fun clear() {
        widgets = emptyList()
        page = ""
    }

    /** @return the messages that bring a new connection up to date. */
    @Synchronized fun resume(): List<JSONObject> = listOfNotNull(
        if (page.isEmpty()) null else JSONObject().put("type", "pluginPage").put("page", page),
        if (widgets.isEmpty()) null else JSONObject().put("type", "widgetsVisible").put("widgets", JSONArray(widgets)),
    )
}
