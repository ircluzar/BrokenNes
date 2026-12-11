using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using Microsoft.JSInterop;

namespace BrokenNes
{
    public partial class Emulator
    {
        // Public wrappers for UI
        public Task SaveStateAsync() => SaveState();
        public Task LoadStateAsync() => LoadState();
        public Task DumpStateAsync(){ DumpState(); return Task.CompletedTask; }

        private async Task SaveState()
        {
            if (session != null) { await SaveSessionStateAsync(); return; }   // a console session (Master System, Game Gear ...): Emulator.Consoles.cs; the NES path below is unchanged
            if (nes == null || stateBusy) return; stateBusy = true;
#if DIAG_LOG
            void Diag(string s){ try { Console.WriteLine($"[SaveStateUI] {DateTime.UtcNow:O} {s}"); } catch {} }
#else
            void Diag(string s) { }
#endif
            DateTime diagStart = DateTime.UtcNow;
            Diag("UI SaveState invoked");
            try
            {
                var saveKey = GetCurrentSaveKey();
                Diag("Requesting atomic savestate snapshot");
                    var raw = await nes.CaptureAtomicSnapshotAsync(2000);
                    Diag(raw==null?"Atomic snapshot returned null":"Atomic snapshot returned length="+raw.Length);
                    if (string.IsNullOrEmpty(raw)) { Status.Set("State capture timed out"); Diag("Empty state early return"); return; }
                string payload = raw; bool compressed = false;
                try
                {
                    Diag("Attempting compression");
                    var gz = CompressString(raw);
                    Diag("Compression produced length="+gz.Length);
                    if (gz.Length < raw.Length * 0.95)
                    { payload = "GZ:" + gz; compressed = true; Diag("Using compressed payload"); }
                    else Diag("Compression not beneficial");
                }
                catch (Exception ex){ Diag("Compression failed: "+ex.Message); }
                Diag("Removing existing chunks (if any)");
                await RemoveExistingChunks(saveKey);
                Diag("Existing chunks removed");
        if (payload.Length <= SaveChunkCharSize)
                {
                    try
                    {
                    await JS.InvokeVoidAsync("nesInterop.saveStateChunk", saveKey, payload);
                    await JS.InvokeVoidAsync("nesInterop.removeStateKey", saveKey + ".manifest");
                        Status.Set(compressed ? "State saved (compressed)" : "State saved");
                        // If saving outside of achievements mode, drop trusted continue flag
                    try { if (_achEngine == null) await ClearTrustedContinueAsync(GetCurrentSaveSlotRomKey()); } catch {}
                        // Persist paired achievements snapshot when achievements are enabled
                        try { if (_achEngine != null) await SaveLatestAchievementSnapshotAsync(); } catch {}
                        Diag("Single chunk save complete");
                    }
                    catch (JSException jsex)
                    {
                        nesController.ErrorMessage = "Save error: " + jsex.Message;
                        Diag("Single chunk save JSException: "+jsex.Message);
                    }
                    return;
                }
                var parts = new List<string>();
                for (int i=0;i<payload.Length;i+=SaveChunkCharSize)
                    parts.Add(payload.Substring(i, Math.Min(SaveChunkCharSize, payload.Length - i)));
                try
                {
                    for (int i=0;i<parts.Count;i++)
                        await JS.InvokeVoidAsync("nesInterop.saveStateChunk", saveKey + $".part{i}", parts[i]);
                    string manifest = $"{{\"version\":1,\"compressed\":{compressed.ToString().ToLowerInvariant()},\"parts\":{parts.Count}}}";
                    await JS.InvokeVoidAsync("nesInterop.saveStateChunk", saveKey + ".manifest", manifest);
                    await JS.InvokeVoidAsync("nesInterop.removeStateKey", saveKey);
                    Status.Set(compressed ? $"State saved in {parts.Count} parts (compressed)" : $"State saved in {parts.Count} parts");
                    // If saving outside of achievements mode, drop trusted continue flag
                    try { if (_achEngine == null) await ClearTrustedContinueAsync(GetCurrentSaveSlotRomKey()); } catch {}
                    // Persist paired achievements snapshot when achievements are enabled
                    try { if (_achEngine != null) await SaveLatestAchievementSnapshotAsync(); } catch {}
                }
                catch (JSException jsex)
                {
                    nesController.ErrorMessage = "Save error (chunked): " + jsex.Message;
                    try { await RemoveExistingChunks(saveKey); } catch {}
                }
            }
            catch (Exception ex)
            {
                nesController.ErrorMessage = "Save error: " + ex.Message;
            }
            finally { stateBusy = false; }
        }

        private async Task LoadState()
        {
            if (session != null) { await LoadSessionStateAsync(); return; }
            if (stateBusy) return; stateBusy = true; bool wasRunning = nesController.IsRunning;
            try
            {
                if (wasRunning) await PauseEmulation();
                string full = string.Empty;
                foreach (var saveKey in GetSaveKeyCandidates())
                {
                    var manifestJson = await JS.InvokeAsync<string>("nesInterop.getStateChunk", saveKey + ".manifest");
                    if (!string.IsNullOrWhiteSpace(manifestJson) && manifestJson.Contains("parts"))
                    {
                        try
                        {
                            int parts = ExtractInt(manifestJson, "parts");
                            bool compressed = manifestJson.Contains("\"compressed\":true");
                            var sb = new StringBuilder();
                            for (int i=0;i<parts;i++)
                            {
                                var part = await JS.InvokeAsync<string>("nesInterop.getStateChunk", saveKey + $".part{i}");
                                if (part == null) { nesController.ErrorMessage = "Load error: missing part " + i; stateBusy=false; return; }
                                sb.Append(part);
                            }
                            full = sb.ToString();
                            if (compressed && full.StartsWith("GZ:")) full = DecompressString(full.Substring(3));
                        }
                        catch (Exception ex) { nesController.ErrorMessage = "Load error (chunked): " + ex.Message; return; }
                    }
                    else
                    {
                        var single = await JS.InvokeAsync<string>("nesInterop.getStateChunk", saveKey);
                        if (!string.IsNullOrWhiteSpace(single))
                        {
                            if (single.StartsWith("GZ:")) { try { full = DecompressString(single.Substring(3)); } catch (Exception ex){ nesController.ErrorMessage = "Decompress error: " + ex.Message; return; } }
                            else full = single;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(full))
                    {
                        break;
                    }
                }
                if (string.IsNullOrWhiteSpace(full)) { Status.Set("No saved state"); return; }
                await ApplyNesStateJsonAsync(full, wasRunning);
            }
            catch (Exception ex) { nesController.ErrorMessage = "Load error: " + ex.Message; }
            finally { stateBusy = false; }
        }

        /// <summary>Puts a NES JSON state (quick slot or a .state file) into the emulator; the caller paused it and holds stateBusy.</summary>
        private async Task ApplyNesStateJsonAsync(string full, bool wasRunning)
        {
                {
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(full);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("romData", out var romEl) && romEl.ValueKind==System.Text.Json.JsonValueKind.Array)
                        {
                            int len = romEl.GetArrayLength(); if (len>0)
                            {
                                var romBytes = new byte[len]; int idx=0; foreach (var v in romEl.EnumerateArray()){ if(idx>=len) break; romBytes[idx++] = (byte)v.GetByte(); }
                                nes = new NesEmulator.NES(); nes.LoadROM(romBytes); try { ApplySelectedCrashBehavior(); } catch {}
                                try { nes.RunFrame(); } catch {}
                                try { nesController.framebuffer = nes.GetFrameBuffer(); await JS.InvokeVoidAsync("nesInterop.drawFrame", "nes-canvas", nesController.framebuffer); } catch {}
                                BuildMemoryDomains();
                                try { if (root.TryGetProperty("romName", out var rnEl) && rnEl.ValueKind==System.Text.Json.JsonValueKind.String) { nes.RomName = rnEl.GetString() ?? nes.RomName; } } catch {}
                                nesController.LastLoadedRomSize = romBytes.Length;
                            }
                        }
                    }
                    catch {}
                    nes?.LoadState(full);
                    // Sync UI core selections and side-effects after LoadState
                    try
                    {
                        if (nes != null)
                        {
                            nesController.CpuCoreSel = NesEmulator.CoreRegistry.ExtractSuffix(nes.GetCpuCoreId(), "CPU_");
                            nesController.PpuCoreSel = NesEmulator.CoreRegistry.ExtractSuffix(nes.GetPpuCoreId(), "PPU_");
                            nesController.ApuCoreSel = NesEmulator.CoreRegistry.ExtractSuffix(nes.GetApuCoreId(), "APU_");
                            // Ensure FamicloneOn flag follows the active APU
                            SetApuCoreSelFromEmu();
                            // Re-apply SoundFont/JS bridges according to selected APU core
                            AutoConfigureForApuCore();
                        }
                    }
                    catch { }
                    try { var savedName = NesEmulator.NES.GetSavedRomName(full); if(!string.IsNullOrWhiteSpace(savedName) && nes!=null) { nes.RomName = savedName; nesController.CurrentRomName = savedName; nesController.RomFileName = savedName; } } catch {}
                    nesController.AutoStaticSuppressed = true;
                    // Re-apply the selected crash behavior after state load
                    try { ApplySelectedCrashBehavior(); } catch {}
                    try { await JS.InvokeVoidAsync("nesInterop.resetAudioTimeline"); } catch {}
                    try { var _ = nes?.GetAudioBuffer(); } catch {}
                    if (nes != null)
                    {
                        nesController.framebuffer = nes.GetFrameBuffer();
                        await JS.InvokeVoidAsync("nesInterop.drawFrame", "nes-canvas", nesController.framebuffer);
                    }
                    // If achievements are enabled, restore the latest paired achievements snapshot
                    try { if (_achEngine != null) await RestoreLatestAchievementSnapshotAsync(); } catch {}
                    if (wasRunning) await StartEmulation();
                    Status.Set("State loaded");   // after the restart: StartEmulation sets "Emulation running...", which hid this (the other consoles never pause for a load)
                    StateHasChanged();
                }
        }

        // ------------------------------------------------------------------ state files (Emulator > State in Lite): the same files the desktop writes
        // NES: the JSON state as a .state file (the desktop's Load State... reads it); other consoles: the raw .bnstate bytes (the desktop's format).
        public async Task DownloadStateFileAsync()
        {
            try
            {
                var s = session;
                if (s != null)
                {
                    if (!s.SupportsState) { Status.Set(s.StateUnsupportedReason); StateHasChanged(); return; }
                    byte[] state = s.SaveState();
                    await JS.InvokeAsync<bool>("nesInterop.downloadBytes", SafeStateName(s.Title) + ".bnstate", state, "application/octet-stream");
                    Status.Set($"State file saved ({state.Length / 1024} KB)");
                }
                else if (nes != null)
                {
                    var raw = await nes.CaptureAtomicSnapshotAsync(2000);
                    if (string.IsNullOrEmpty(raw)) { Status.Set("State capture timed out"); StateHasChanged(); return; }
                    string rom = string.IsNullOrEmpty(nesController.CurrentRomName) ? "brokennes" : System.IO.Path.GetFileNameWithoutExtension(nesController.CurrentRomName);
                    await JS.InvokeAsync<bool>("nesInterop.downloadBytes", SafeStateName(rom) + ".state", Encoding.UTF8.GetBytes(raw), "application/json");
                    Status.Set("State file saved");
                }
            }
            catch (Exception ex) { nesController.ErrorMessage = "Save error: " + ex.Message; Status.Set(nesController.ErrorMessage); }
            StateHasChanged();
        }

        public async Task UploadStateFileAsync()
        {
            byte[]? data;
            try { data = await JS.InvokeAsync<byte[]?>("liteMenu.pickFileBytes", ".state,.bnstate,.json"); }
            catch (Exception ex) { Status.Set("Could not read the file: " + ex.Message); StateHasChanged(); return; }
            if (data == null || data.Length == 0) return;   // cancelled
            var s = session;
            if (s != null)
            {
                if (!s.SupportsState) { Status.Set(s.StateUnsupportedReason); StateHasChanged(); return; }
                ClearStateCoreFix();
                try
                {
                    s.LoadState(data);   // refuses a state of another game / sound unit with the reason
                    try { await JS.InvokeVoidAsync("nesInterop.resetAudioTimeline"); } catch { }
                    if (nesController.ErrorMessage?.StartsWith("Load error", StringComparison.Ordinal) == true) nesController.ErrorMessage = "";
                    Status.Set("State file loaded");
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                { nesController.ErrorMessage = "Load error: " + ex.Message; Status.Set(nesController.ErrorMessage); }   // no one-tap core switch here: that button reloads the quick slot, not this file
                catch (Exception ex) { nesController.ErrorMessage = "Load error: " + ex.Message; Status.Set(nesController.ErrorMessage); }
                StateHasChanged();
                return;
            }
            string full;
            try { full = Encoding.UTF8.GetString(data); if (full.StartsWith("GZ:")) full = DecompressString(full.Substring(3)); }
            catch (Exception ex) { Status.Set("Load error: " + ex.Message); StateHasChanged(); return; }
            if (!full.TrimStart().StartsWith("{")) { nesController.ErrorMessage = "Load error: not a NES .state file (load a game of that console first for a .bnstate)"; Status.Set(nesController.ErrorMessage); StateHasChanged(); return; }
            if (stateBusy) return; stateBusy = true; bool wasRunning = nesController.IsRunning;
            try
            {
                if (wasRunning) await PauseEmulation();
                await ApplyNesStateJsonAsync(full, wasRunning);
            }
            catch (Exception ex) { nesController.ErrorMessage = "Load error: " + ex.Message; Status.Set(nesController.ErrorMessage); }
            finally { stateBusy = false; }
        }

        private static string SafeStateName(string name)
        {
            var bad = System.IO.Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(); foreach (var c in name ?? "") sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
            return sb.Length == 0 ? "brokennes" : sb.ToString();
        }

        private void DumpState()
        {
            if (nes == null) return; try { debugDump = nes.GetStateDigest(); } catch (Exception ex) { debugDump = "dump err: "+ex.Message; }
            StateHasChanged();
        }

        private static string CompressString(string input)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(input);
            using var ms = new MemoryStream();
            using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, true))
            { gzip.Write(bytes, 0, bytes.Length); }
            return Convert.ToBase64String(ms.ToArray());
        }
        private static string DecompressString(string base64)
        {
            var data = Convert.FromBase64String(base64);
            using var ms = new MemoryStream(data);
            using var gzip = new GZipStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream(); gzip.CopyTo(outMs);
            return System.Text.Encoding.UTF8.GetString(outMs.ToArray());
        }
        private int ExtractInt(string json, string prop)
        {
            try { var token = "\""+prop+"\":"; int idx = json.IndexOf(token, StringComparison.Ordinal); if (idx>=0){ idx += token.Length; int end=idx; while(end<json.Length && char.IsDigit(json[end])) end++; if (int.TryParse(json.Substring(idx,end-idx), out var val)) return val; } } catch {}
            return 0;
        }
        private async Task RemoveExistingChunks(string saveKey)
        {
            try
            {
                var manifestJson = await JS.InvokeAsync<string>("nesInterop.getStateChunk", saveKey + ".manifest");
                if (!string.IsNullOrWhiteSpace(manifestJson) && manifestJson.Contains("parts"))
                {
                    int parts = ExtractInt(manifestJson, "parts");
                    for (int i=0;i<parts;i++)
                        await JS.InvokeVoidAsync("nesInterop.removeStateKey", saveKey + $".part{i}");
                    await JS.InvokeVoidAsync("nesInterop.removeStateKey", saveKey + ".manifest");
                }
            }
            catch { }
        }

        // ===== Trusted DeckBuilder Continue helpers =====
        private async Task SetTrustedContinueAsync(string romKey, string? title)
        {
            try { await _gameSaveService.SetPendingDeckContinueAsync(romKey, title); } catch { }
        }

    private async Task ClearTrustedContinueAsync(string? romKey)
    { try { await _gameSaveService.ClearPendingDeckContinueAsync(romKey); } catch { } }
    }
}
