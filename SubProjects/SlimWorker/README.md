# SlimWorker

The smallest host of the slim core library: NES and Game Boy in a Web Worker, no page, no Blazor. The guide is `docs/slim-library.md`.

    dotnet publish SubProjects/SlimWorker -c Release -o <folder>

Serve `<folder>/wwwroot` over http and start `worker.js` as a module worker. `tools/slim-test/run.mjs` builds and tests it.
