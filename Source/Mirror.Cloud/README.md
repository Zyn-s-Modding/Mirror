# API Outline
Currently ran at port 1500. Use `localhost:1500/api/` as the base endpoint.

### `GET` /metadata/
Returns information about the currently running game.

```json
{
  "name": "{game_name}"
}
```

### `GET` /export/

RAW parameter is used to get the raw exports of an object:
```json
{
  "exports": {
    ...
  }
}
```

Without raw it can either return a texture or sound wave, or fallback to exports of the object.


### Reflection bridge, `/bridge/...`

How the asset browser's **Export To UE** reaches an Unreal Editor running Reflection. Mirror can't
reach the editor, so the editor asks: Reflection holds `GET /bridge/next` open and Mirror answers the
moment an export is queued. Reflection then reports against the job it was given.

| Request | Who asks | What for |
| --- | --- | --- |
| `GET /bridge/next?editor=&project=&projectFile=&engine=&plugin=&wait=10&can=where` | Reflection | Waits up to `wait` seconds for work. `200` with `{ kind: "export", id, build, buildName, paths }` or `{ kind: "where", id, project, profile, paths }`, or `204` when there was none. Only an editor that says `can=where` is asked where things land. |
| `POST /bridge/queries/{id}` | Reflection | Answers a `where`: `{ editor, results: [{ path, editorPath, lands, by }] }`, worked out from that editor's own redirects. |
| `GET /bridge/where?path=` | anyone | Asks a connected editor where a path would land, the way the asset browser's details pane does. |
| `POST /bridge/jobs/{id}/start` | Reflection | It has started on the job. |
| `POST /bridge/jobs/{id}/log` | Reflection | `{ editor, lines: [{ seq, time, category, verbosity, text }] }`, what it logged since the last post. |
| `POST /bridge/jobs/{id}/finish` | Reflection | `{ editor, lines, results: [{ path, reflected }], issues: [...] }` |
| `POST /bridge/jobs` | anyone | Queues an export like the asset browser does: `{ paths, build?, target? }`. |
| `GET /bridge/jobs/{id}` | anyone | One export with everything Reflection said about it. |
| `GET /bridge/status` | anyone | Connected editors and recent exports. |

A queued export waits five minutes for an editor before it is given up on. In the editor,
`Reflection.Mirror.Bridge 0` stops it asking. `-run=ReflectImport -mirrorbridge [-bridgeidle=<seconds>]`
serves the bridge from a commandlet, with nobody at the editor.
