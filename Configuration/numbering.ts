import { create, equals, fromJson, toJsonString, type JsonValue } from "@bufbuild/protobuf";
import { ChannelNumberingSchema } from "../channel_numbering_pb.js";

declare const ApiClient: {
    getUrl(path: string): string;
    getJSON(url: string): Promise<JsonValue>;
    ajax(options: { type: string; url: string; contentType: string; data: string }): Promise<unknown>;
};

const url = () => ApiClient.getUrl("api/tvguide/channel-numbering");
const start = document.querySelector<HTMLInputElement>("#startingNumber")!;
let saved = create(ChannelNumberingSchema);

// The dashboard rebuilds all cards on add/delete. Reuse the inputs so edits
// (even incomplete values) survive until the user submits the form.
const fields = new Map<string, HTMLLabelElement>();

async function load() {
    fields.clear();
    saved = fromJson(ChannelNumberingSchema, await ApiClient.getJSON(url()));
    start.valueAsNumber = saved.startingNumber;
}

function genres(discovered: string[]) {
    // Keep assignments editable when a genre disappears from the library.
    return Array.from(new Set([...discovered, ...Object.keys(saved.genreNumbers)]));
}

function field(kind: "genre" | "custom", key: string, name: string) {
    const id = kind + ":" + key;
    const existing = fields.get(id);
    if (existing) return existing;

    const label = document.createElement("label");
    label.className = "channelNumber";
    label.textContent = "Number";
    const input = document.createElement("input");
    input.type = "number";
    input.min = start.min;
    input.max = start.max;
    input.placeholder = "Auto";
    input.setAttribute("aria-label", "Channel number for " + name);
    input.dataset[kind] = key;
    input.dataset.channelName = name;
    const numbers = kind === "genre" ? saved.genreNumbers : saved.customNumbers;
    if (typeof numbers[key] === "number") input.valueAsNumber = numbers[key];
    label.appendChild(input);
    fields.set(id, label);
    return label;
}

function prepareSave() {
    const settings = create(ChannelNumberingSchema);
    if (start.valueAsNumber !== settings.startingNumber) settings.startingNumber = start.valueAsNumber;

    const assigned = new Map<number, string>();
    for (const input of document.querySelectorAll<HTMLInputElement>("#channelsList .channelNumber input")) {
        if (!input.value) continue;
        const number = input.valueAsNumber;
        const previous = assigned.get(number);
        if (previous) {
            input.setCustomValidity("Number " + number + " is already assigned to " + previous + ".");
            input.reportValidity();
            input.setCustomValidity("");
            return null;
        }
        const { genre, custom } = input.dataset;
        assigned.set(number, input.dataset.channelName!);
        if (genre !== undefined) settings.genreNumbers[genre] = number;
        else settings.customNumbers[custom!] = number;
    }

    return async () => {
        if (equals(ChannelNumberingSchema, saved, settings)) return;
        await ApiClient.ajax({
            type: "PUT", url: url(), contentType: "application/json",
            data: toJsonString(ChannelNumberingSchema, settings),
        });
        saved = settings;
    };
}

export { load, genres, field, prepareSave };
