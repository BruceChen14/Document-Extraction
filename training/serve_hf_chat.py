r"""
Lightweight Local PyTorch / Transformers Ollama-Compatible Chat Server (for Phi-4-mini & HF QLoRA models).

Why this exists:
- Ollama's GGUF converter / BPE tokenizer had compatibility regressions on Microsoft Phi-4-mini-instruct
  (wrong phi3.rope.dimension_count, 25-token prompt mismatch, and ~30x slowdown under format="json").
- This server speaks the exact Ollama `/api/chat` JSON contract using the exact HuggingFace tokenizer
  and PyTorch weights used during QLoRA training, with lazy loading and explicit `POST /unload` VRAM
  release so it safely coexists with Ollama on a single 8 GB RTX 5060 GPU.

Usage examples:
    # Serve merged FP16/BF16 model (4-bit NF4 quantized on GPU, ~2.8 GB VRAM):
    D:\llm_train_env\python.exe training/serve_hf_chat.py ^
        --model-path training/outputs/dg_request_phi4_mini_v2/merged_fp16 ^
        --served-name dg-request-phi4-mini:v2 ^
        --port 11435 --load-in-4bit

    # Or serve base model + PEFT LoRA adapter directly (no merge step required):
    D:\llm_train_env\python.exe training/serve_hf_chat.py ^
        --model-path microsoft/Phi-4-mini-instruct ^
        --adapter-path training/outputs/dg_request_phi4_mini_v2/final_adapter ^
        --served-name dg-request-phi4-mini:v2 ^
        --port 11435 --load-in-4bit
"""
from __future__ import annotations

import argparse
import gc
import json
import os
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any, Optional


class LazyHFModelRuntime:
    def __init__(
        self,
        model_path: str,
        adapter_path: Optional[str],
        served_name: str,
        load_in_4bit: bool = True,
    ) -> None:
        self.model_path = model_path
        self.adapter_path = adapter_path
        self.served_name = served_name
        self.load_in_4bit = load_in_4bit
        self._lock = threading.Lock()
        self._model: Any = None
        self._tokenizer: Any = None

    @property
    def is_loaded(self) -> bool:
        return self._model is not None and self._tokenizer is not None

    def _ensure_loaded(self) -> None:
        if self.is_loaded:
            return
        import torch
        from transformers import AutoModelForCausalLM, AutoTokenizer, BitsAndBytesConfig

        os.environ.setdefault("HF_HOME", r"D:\hf_cache")
        os.environ.setdefault("TOKENIZERS_PARALLELISM", "false")

        t0 = time.monotonic()
        tok_src = self.adapter_path if self.adapter_path else self.model_path
        print(f"[HFServer] Loading tokenizer from {tok_src}...")
        tokenizer = AutoTokenizer.from_pretrained(tok_src, trust_remote_code=False)
        if tokenizer.pad_token is None:
            tokenizer.pad_token = tokenizer.eos_token

        use_bf16 = torch.cuda.is_available() and torch.cuda.is_bf16_supported()
        compute_dtype = torch.bfloat16 if use_bf16 else torch.float16

        load_kwargs: dict[str, Any] = {
            "device_map": "auto",
            "dtype": compute_dtype,
            "attn_implementation": "sdpa",
            "use_kernels": False,
        }
        if self.load_in_4bit and torch.cuda.is_available():
            load_kwargs["quantization_config"] = BitsAndBytesConfig(
                load_in_4bit=True,
                bnb_4bit_quant_type="nf4",
                bnb_4bit_compute_dtype=compute_dtype,
                bnb_4bit_use_double_quant=True,
            )

        print(f"[HFServer] Loading model from {self.model_path} (4bit={self.load_in_4bit})...")
        model = AutoModelForCausalLM.from_pretrained(self.model_path, **load_kwargs)
        if self.adapter_path:
            from peft import PeftModel

            print(f"[HFServer] Attaching PEFT LoRA adapter from {self.adapter_path}...")
            model = PeftModel.from_pretrained(model, self.adapter_path)

        model.eval()
        self._tokenizer = tokenizer
        self._model = model
        print(f"[HFServer] Model ready as '{self.served_name}' in {time.monotonic() - t0:.1f}s.")

    def unload(self) -> bool:
        with self._lock:
            was_loaded = self.is_loaded
            self._model = None
            self._tokenizer = None
            gc.collect()
            try:
                import torch

                if torch.cuda.is_available():
                    torch.cuda.empty_cache()
                    torch.cuda.ipc_collect()
            except Exception:
                pass
            if was_loaded:
                print("[HFServer] Unloaded model and released CUDA VRAM.")
            return was_loaded

    def chat(
        self,
        messages: list[dict[str, str]],
        temperature: float = 0.0,
        max_new_tokens: int = 4096,
    ) -> dict[str, Any]:
        import torch

        with self._lock:
            self._ensure_loaded()
            t0 = time.monotonic()

            prompt_text = self._tokenizer.apply_chat_template(
                messages,
                tokenize=False,
                add_generation_prompt=True,
            )
            inputs = self._tokenizer(prompt_text, return_tensors="pt", add_special_tokens=False)
            device = next(self._model.parameters()).device
            inputs = {k: v.to(device) for k, v in inputs.items()}
            prompt_len = int(inputs["input_ids"].shape[1])

            gen_kwargs: dict[str, Any] = {
                "max_new_tokens": int(max_new_tokens),
                "do_sample": bool(temperature > 0.0),
                "pad_token_id": self._tokenizer.pad_token_id,
                "eos_token_id": self._tokenizer.eos_token_id,
                "use_cache": True,
            }
            if temperature > 0.0:
                gen_kwargs["temperature"] = float(temperature)

            with torch.inference_mode():
                out_ids = self._model.generate(**inputs, **gen_kwargs)

            new_tokens = out_ids[0][prompt_len:]
            eval_count = int(new_tokens.shape[0])
            content = self._tokenizer.decode(new_tokens, skip_special_tokens=True).strip()
            total_ns = int((time.monotonic() - t0) * 1e9)

            return {
                "model": self.served_name,
                "message": {
                    "role": "assistant",
                    "content": content,
                },
                "done": True,
                "done_reason": "stop" if eval_count < max_new_tokens else "length",
                "prompt_eval_count": prompt_len,
                "eval_count": eval_count,
                "total_duration": total_ns,
            }


def create_handler(runtime: LazyHFModelRuntime):
    class HFChatHandler(BaseHTTPRequestHandler):
        def log_message(self, fmt: str, *args: Any) -> None:
            print(f"[HFServer] {self.address_string()} - {fmt % args}")

        def _send_json(self, status: int, payload: dict[str, Any]) -> None:
            body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self) -> None:
            if self.path in {"/", "/health", "/api/tags"}:
                self._send_json(
                    200,
                    {
                        "status": "ok",
                        "loaded": runtime.is_loaded,
                        "models": [{"name": runtime.served_name, "model": runtime.served_name}],
                    },
                )
            else:
                self._send_json(404, {"error": f"Unknown path: {self.path}"})

        def do_POST(self) -> None:
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length) if length > 0 else b"{}"
            try:
                body = json.loads(raw.decode("utf-8")) if raw else {}
            except json.JSONDecodeError as ex:
                self._send_json(400, {"error": f"Invalid JSON body: {ex}"})
                return

            if self.path == "/unload":
                was_loaded = runtime.unload()
                self._send_json(200, {"unloaded": was_loaded})
                return

            if self.path == "/api/chat":
                messages = body.get("messages") or []
                options = body.get("options") or {}
                temperature = float(options.get("temperature", 0.0))
                max_tokens = int(options.get("num_predict", 4096))
                try:
                    resp = runtime.chat(
                        messages=messages,
                        temperature=temperature,
                        max_new_tokens=max_tokens,
                    )
                    self._send_json(200, resp)
                except Exception as ex:
                    self._send_json(500, {"error": f"Inference error: {ex}"})
                return

            self._send_json(404, {"error": f"Unknown path: {self.path}"})

    return HFChatHandler


def main() -> int:
    parser = argparse.ArgumentParser(description="Local Ollama-compatible PyTorch/Transformers Chat Server")
    parser.add_argument("--model-path", required=True, help="Local HF model directory or HuggingFace model ID")
    parser.add_argument("--adapter-path", default=None, help="Optional PEFT LoRA adapter directory")
    parser.add_argument("--served-name", default="hf-local:latest", help="Model name reported in API responses")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=11435)
    parser.add_argument("--load-in-4bit", action="store_true", help="Load base weights in 4-bit NF4 for 8GB VRAM")
    parser.add_argument("--preload", action="store_true", help="Load model immediately on startup instead of lazy load")
    args = parser.parse_args()

    runtime = LazyHFModelRuntime(
        model_path=args.model_path,
        adapter_path=args.adapter_path,
        served_name=args.served_name,
        load_in_4bit=args.load_in_4bit,
    )
    if args.preload:
        runtime._ensure_loaded()

    server = ThreadingHTTPServer((args.host, args.port), create_handler(runtime))
    print(f"[HFServer] Listening on http://{args.host}:{args.port} (model={args.served_name}, lazy={not args.preload})")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        runtime.unload()
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
