"""Run one shared-index or private-document RAG turn through a bounded JSON pipe."""

import argparse
from contextlib import redirect_stderr, redirect_stdout
import importlib
import importlib.metadata
import json
import logging
import os
from pathlib import Path
import sys
import uuid


MAXIMUM_REQUEST_BYTES = 262_144
MAXIMUM_ATTACHMENT_UNITS = 4_000_000
MAXIMUM_PIPE_BYTES = MAXIMUM_REQUEST_BYTES + 6 * MAXIMUM_ATTACHMENT_UNITS + 40_000
MAXIMUM_QUESTION_UNITS = 4_000
MAXIMUM_OUTPUT_UNITS = 32_000
MAXIMUM_PENDING_UNITS = 6_000
MAXIMUM_MESSAGES = 20
MAXIMUM_TOKEN_UNITS = 4_000
MAXIMUM_CLARIFICATION_ROUNDS = 4
RUNTIME_PACKAGES = (
    "langgraph", "langchain-core", "langchain-openai", "llama-index-core",
    "llama-index-embeddings-openai", "llama-index-llms-openai",
    "llama-index-readers-file", "nest-asyncio2", "pydantic", "python-dotenv",
)
RUNTIME_FILES = (
    "graph.py", "main.py", "config.py",
    "storage/hierarchical/docstore.json", "storage/knowledge_graph/docstore.json",
)
PROVIDER_SETTINGS = ("OPENAI_API_KEY", "OPENAI_API_BASE")


class InvalidRequest(ValueError):
    pass


class InvalidOutput(ValueError):
    pass


def utf16_length(value):
    return len(value.encode("utf-16-le")) // 2


def bounded_text(value, maximum):
    if not isinstance(value, str) or not value.strip() or "\0" in value:
        raise InvalidRequest()
    try:
        if utf16_length(value) > maximum:
            raise InvalidRequest()
    except UnicodeEncodeError as error:
        raise InvalidRequest() from error
    return value


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise InvalidRequest()
        result[key] = value
    return result


def reject_constant(value):
    raise InvalidRequest()


def validate_pending(value):
    if value is None:
        return None
    if not isinstance(value, dict) or set(value) != {
        "userQuery", "clarificationHistory", "clarificationQuestion"
    }:
        raise InvalidRequest()
    bounded_text(value["userQuery"], MAXIMUM_QUESTION_UNITS)
    bounded_text(value["clarificationQuestion"], MAXIMUM_QUESTION_UNITS)
    history = value["clarificationHistory"]
    if not isinstance(history, list) or len(history) >= MAXIMUM_CLARIFICATION_ROUNDS:
        raise InvalidRequest()
    for turn in history:
        if not isinstance(turn, dict) or set(turn) != {"question", "answer"}:
            raise InvalidRequest()
        bounded_text(turn["question"], MAXIMUM_QUESTION_UNITS)
        bounded_text(turn["answer"], MAXIMUM_QUESTION_UNITS)
    if utf16_length(json.dumps(value, ensure_ascii=False, separators=(",", ":"))) > MAXIMUM_PENDING_UNITS:
        raise InvalidRequest()
    return value


def validate_attachments(files):
    if not isinstance(files, list) or not 1 <= len(files) <= 20:
        raise InvalidRequest()
    remaining = MAXIMUM_ATTACHMENT_UNITS
    seen = set()
    for file in files:
        if not isinstance(file, dict) or set(file) != {"id", "name", "text"}:
            raise InvalidRequest()
        identifier = bounded_text(file["id"], 36)
        try:
            parsed = uuid.UUID(identifier)
        except ValueError as error:
            raise InvalidRequest() from error
        if str(parsed) != identifier or not parsed.int or identifier in seen:
            raise InvalidRequest()
        seen.add(identifier)
        name = bounded_text(file["name"], 255)
        if any(ch in "/\\" or ord(ch) < 32 or 127 <= ord(ch) <= 159 for ch in name):
            raise InvalidRequest()
        remaining -= utf16_length(bounded_text(file["text"], remaining))
    return files


def read_request(source):
    raw = source.read(MAXIMUM_PIPE_BYTES + 1)
    if len(raw) > MAXIMUM_PIPE_BYTES:
        raise InvalidRequest()
    try:
        request = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_object,
                             parse_constant=reject_constant)
    except (UnicodeDecodeError, json.JSONDecodeError, RecursionError) as error:
        raise InvalidRequest() from error
    if not isinstance(request, dict) or set(request) - {"question", "messages", "pending", "attachments"}:
        raise InvalidRequest()
    if "attachments" not in request and len(raw) > MAXIMUM_REQUEST_BYTES:
        raise InvalidRequest()
    bounded_text(request.get("question"), MAXIMUM_QUESTION_UNITS)
    messages = request.get("messages", [])
    if not isinstance(messages, list) or len(messages) > MAXIMUM_MESSAGES:
        raise InvalidRequest()
    total = 0
    for message in messages:
        if not isinstance(message, dict) or set(message) != {"role", "content"}:
            raise InvalidRequest()
        if message["role"] not in ("user", "assistant"):
            raise InvalidRequest()
        content = bounded_text(message["content"], MAXIMUM_OUTPUT_UNITS)
        total += utf16_length(content)
    if total > MAXIMUM_OUTPUT_UNITS:
        raise InvalidRequest()
    pending = validate_pending(request.get("pending"))
    if pending is not None:
        updated = dict(pending, clarificationHistory=pending["clarificationHistory"] + [{
            "question": pending["clarificationQuestion"], "answer": request["question"]
        }])
        if utf16_length(json.dumps(updated, ensure_ascii=False, separators=(",", ":"))) > MAXIMUM_PENDING_UNITS:
            raise InvalidRequest()
    result = {"question": request["question"], "messages": messages, "pending": pending}
    if "attachments" in request:
        if pending is not None or len(json.dumps(result, ensure_ascii=False).encode()) > MAXIMUM_REQUEST_BYTES:
            raise InvalidRequest()
        result["attachments"] = validate_attachments(request["attachments"])
    return result


def load_runtime(root, load_indexes=True, private=False, progress=None):
    directory = Path(root).resolve(strict=True)
    if not directory.is_dir():
        raise OSError()
    for relative in RUNTIME_FILES:
        if private and relative.startswith("storage/"):
            continue
        if not (directory / relative).is_file():
            raise OSError()
        with (directory / relative).open("rb") as source:
            source.read(1)
    os.chdir(directory)
    sys.path.insert(0, str(directory))
    if progress:
        progress("imports")
    if private:
        # This process serves exactly one turn. Override dotenv before importing any clients.
        os.environ.update(LANGSMITH_TRACING="false", LANGCHAIN_TRACING_V2="false",
                          LANGCHAIN_TRACING="false", LANGSMITH_API_KEY="", LANGCHAIN_API_KEY="")
    main_module = importlib.import_module("main")
    graph_module = importlib.import_module("graph")
    config_module = importlib.import_module("config")
    message_module = importlib.import_module("langchain_core.messages")
    if not config_module.OPENAI_API_KEY.strip() or not config_module.OPENAI_API_BASE.strip():
        raise OSError()
    if graph_module.MAX_CLARIFICATION_ROUNDS != MAXIMUM_CLARIFICATION_ROUNDS:
        raise OSError()
    if private:
        if not callable(getattr(graph_module, "retrieve_attachments", None)):
            raise OSError()
    elif load_indexes:
        if progress:
            progress("indexes")
        main_module.load_retrievers()
    return graph_module, message_module


def diagnose_runtime(root):
    """Inspect local prerequisites without importing the RAG or calling providers."""
    issues = []
    missing_packages = []
    for package in RUNTIME_PACKAGES:
        try:
            importlib.metadata.version(package)
        except importlib.metadata.PackageNotFoundError:
            missing_packages.append(package)
    if missing_packages:
        issues.append({
            "code": "MISSING_PACKAGES", "packages": missing_packages,
            "action": "Install the backend Bridge/requirements.lock into this interpreter "
                      "with -m pip install --require-hashes -r <requirements.lock>.",
        })
    try:
        directory = Path(root).resolve(strict=True)
        if not directory.is_dir():
            raise OSError()
    except (OSError, RuntimeError, ValueError):
        issues.append({
            "code": "RAG_ROOT_UNAVAILABLE",
            "action": "Set --rag-root to the existing Python RAG checkout directory.",
        })
    else:
        missing_files = []
        for relative in RUNTIME_FILES:
            try:
                with (directory / relative).open("rb") as source:
                    source.read(1)
            except OSError:
                missing_files.append(relative)
        if missing_files:
            issues.append({
                "code": "RAG_FILES_UNAVAILABLE", "files": missing_files,
                "action": "Restore the checkout files and its existing hierarchical/property-graph indexes. "
                          "To build missing indexes, follow the RAG README after provider setup; "
                          "index construction calls the configured providers.",
            })
        settings = dict(os.environ)
        needs_dotenv = any(name not in settings for name in PROVIDER_SETTINGS)
        dotenv_unverified = False
        if needs_dotenv and (directory / ".env").is_file():
            try:
                dotenv = importlib.import_module("dotenv")
                # Match load_dotenv's environment precedence, including interpolation,
                # without mutating this process environment.
                values = dotenv.main.DotEnv(directory / ".env", encoding="utf-8", override=False).dict()
                settings = {**values, **settings}
            except (Exception, SystemExit):
                dotenv_unverified = True
                issues.append({
                    "code": "PROVIDER_FILE_UNVERIFIED",
                    "action": "Install python-dotenv from requirements.lock and check that the RAG .env "
                              "is readable UTF-8, then rerun --diagnose. Values are never printed.",
                })
        missing_settings = [name for name in PROVIDER_SETTINGS
                            if not str(settings.get(name) or "").strip() and
                            (not dotenv_unverified or name in os.environ)]
        if missing_settings:
            issues.append({
                "code": "MISSING_PROVIDER_SETTINGS", "settings": missing_settings,
                "action": "Set nonempty provider values in this process environment or the RAG .env. "
                          "An existing empty environment variable overrides the .env value.",
            })
    return {
        "diagnosticsPassed": not issues,
        "pythonVersion": ".".join(map(str, sys.version_info[:3])),
        "issues": issues,
        "nextStep": "After resolving these issues, run --check with the same interpreter and --rag-root. "
                    "Diagnostics do not establish import compatibility, full index integrity or model access.",
    }


def token_parts(text):
    piece = []
    size = 0
    for character in text:
        units = 2 if ord(character) > 0xFFFF else 1
        if size + units > MAXIMUM_TOKEN_UNITS:
            yield "".join(piece)
            piece = []
            size = 0
        piece.append(character)
        size += units
    if piece:
        yield "".join(piece)


def execute_turn(request, runtime, emit, progress=None):
    graph_module, message_module = runtime
    pending = request["pending"]
    history = [] if pending is None else pending["clarificationHistory"] + [{
        "question": pending["clarificationQuestion"], "answer": request["question"]
    }]
    query = request["question"] if pending is None else pending["userQuery"]
    messages = [
        (message_module.HumanMessage if message["role"] == "user" else message_module.AIMessage)(
            content=message["content"]) for message in request["messages"]
    ]
    inputs = {
        "user_query": query, "messages": messages,
        "clarification_history": history, "clarification_rounds": len(history),
        "clarification_answer": request["question"] if pending else "",
    }
    if request.get("attachments"):
        if progress:
            progress("attachments")
        inputs["attachment_results"] = graph_module.retrieve_attachments(query, request["attachments"])
        if not inputs["attachment_results"]:
            raise InvalidOutput()
        if progress:
            progress("generation")
    elif progress:
        progress("analysis")
    config = {"configurable": {"thread_id": str(uuid.uuid4())}}
    output = []
    total = 0

    def send_token(text):
        nonlocal total
        if not isinstance(text, str) or "\0" in text:
            raise InvalidOutput()
        try:
            total += utf16_length(text)
        except UnicodeEncodeError as error:
            raise InvalidOutput() from error
        if total > MAXIMUM_OUTPUT_UNITS:
            raise InvalidOutput()
        output.append(text)
        for part in token_parts(text):
            emit({"token": part})

    completed_retrievers = set()
    modes = ["messages", "updates"] if progress else "messages"
    for chunk in graph_module.graph.stream(inputs, config, stream_mode=modes, version="v2"):
        if progress and isinstance(chunk, dict) and chunk.get("type") == "updates":
            for node, update in chunk["data"].items():
                if node == graph_module.QUERY_ANALYZER:
                    clarify = update.get("needs_clarification") and len(history) < MAXIMUM_CLARIFICATION_ROUNDS
                    progress("clarification" if clarify else "brief")
                elif node == "brief_generator":
                    progress("retrieval")
                elif node in ("hierarchical_retriever", "knowledge_graph_retriever"):
                    completed_retrievers.add(node)
                    if len(completed_retrievers) == 2:
                        progress("generation")
            continue
        if not isinstance(chunk, dict) or chunk.get("type") != "messages":
            continue
        message, metadata = chunk["data"]
        if metadata.get("langgraph_node") != graph_module.ANSWER_GENERATOR:
            continue
        text = graph_module.message_text(message)
        if text:
            if progress and not output:
                progress("streaming")
            send_token(text)

    snapshot = graph_module.graph.get_state(config)
    state = snapshot.values
    if snapshot.next:
        if tuple(snapshot.next) != (graph_module.QUERY_ANALYZER,) or output:
            raise InvalidOutput()
        updated = {
            "userQuery": query, "clarificationHistory": history,
            "clarificationQuestion": state.get("clarification_question"),
        }
        try:
            validate_pending(updated)
        except InvalidRequest as error:
            raise InvalidOutput() from error
        send_token(updated["clarificationQuestion"])
    else:
        updated = None
        answer = state.get("final_answer")
        if not isinstance(answer, str) or not answer.strip():
            raise InvalidOutput()
        if not output:
            send_token(answer)
        elif "".join(output) != answer:
            raise InvalidOutput()
    emit({"done": True, "pending": updated})


def write_event(output, value):
    output.write(json.dumps(value, ensure_ascii=False, separators=(",", ":")) + "\n")
    output.flush()


def failure_code(error):
    """Allow only fixed classifications across the pipe, never exception messages."""
    codes = {
        "APITimeoutError": "RAG_TIMEOUT", "ReadTimeout": "RAG_TIMEOUT", "ConnectTimeout": "RAG_TIMEOUT",
        "AuthenticationError": "PROVIDER_AUTH", "PermissionDeniedError": "PROVIDER_AUTH",
        "RateLimitError": "PROVIDER_LIMIT", "APIConnectionError": "PROVIDER_CONNECTION",
        "BadRequestError": "PROVIDER_REQUEST", "NotFoundError": "PROVIDER_REQUEST",
    }
    for _ in range(6):
        if isinstance(error, TimeoutError):
            return "RAG_TIMEOUT"
        if type(error).__name__ in codes:
            return codes[type(error).__name__]
        error = error.__cause__ or error.__context__
        if not error:
            break
    return "RAG_FAILED"


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rag-root", required=True)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", action="store_true")
    mode.add_argument("--diagnose", action="store_true",
                      help="Report local package, provider-setting and index prerequisites without model calls.")
    options = parser.parse_args(arguments)
    sys.dont_write_bytecode = True
    output = sys.stdout
    emit = lambda value: write_event(output, value)
    if options.diagnose:
        logging.disable(logging.CRITICAL)
        with open(os.devnull, "w", encoding="utf-8") as discard, redirect_stdout(discard), redirect_stderr(discard):
            try:
                report = diagnose_runtime(options.rag_root)
            except (Exception, SystemExit):
                report = {
                    "diagnosticsPassed": False,
                    "issues": [{
                        "code": "DIAGNOSTICS_UNAVAILABLE",
                        "action": "Check that this interpreter's package metadata and the RAG directory are readable, "
                                  "then rerun --diagnose.",
                    }],
                }
        emit(report)
        return 0 if report["diagnosticsPassed"] else 1
    try:
        request = None if options.check else read_request(sys.stdin.buffer)
    except InvalidRequest:
        emit({"error": "RAG_INVALID_REQUEST"})
        return 1
    logging.disable(logging.CRITICAL)
    progress = None
    if not options.check and os.getenv("CRA_RAG_PROGRESS") == "1":
        progress = lambda stage: emit({"stage": stage})
    with open(os.devnull, "w", encoding="utf-8") as discard, redirect_stdout(discard), redirect_stderr(discard):
        try:
            runtime = load_runtime(options.rag_root, load_indexes=not options.check,
                                   private=bool(request and request.get("attachments")), progress=progress)
        except (Exception, SystemExit):
            emit({"error": "RAG_UNAVAILABLE"})
            return 1
        if options.check:
            emit({"ready": True})
            return 0
        try:
            execute_turn(request, runtime, emit, progress)
        except BrokenPipeError:
            return 1
        except (Exception, SystemExit) as error:
            emit({"error": failure_code(error)})
            return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
