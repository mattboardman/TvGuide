export default {
    globalName: "channelNumbers",
    // Jellyfin Web treats template substitutions anywhere in the page as
    // translation keys, including those inside bundled dependencies.
    supported: { "template-literal": false },
};
