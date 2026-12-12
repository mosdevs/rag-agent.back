"""Run the unchanged RAG library through a bounded, one-turn JSON pipe."""

import argparse
from contextlib import redirect_stderr, redirect_stdout
import importlib
import json
import logging
import os
from pathlib import Path
import sys
import uuid


MAXIMUM_REQUEST_BYTES = 262_144
MAXIMUM_QUESTION_UNITS = 4_000
MAXIMUM_OUTPUT_UNITS = 32_000
MAXIMUM_PENDING_UNITS = 6_000
MAXIMUM_MESSAGES = 20
MAXIMUM_TOKEN_UNITS = 4_000
MAXIMUM_CLARIFICATION_ROUNDS = 4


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


def read_request(source):
    raw = source.read(MAXIMUM_REQUEST_BYTES + 1)
    if len(raw) > MAXIMUM_REQUEST_BYTES:
        raise InvalidRequest()
    try:
        request = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_object,
                             parse_constant=reject_constant)
    except (UnicodeDecodeError, json.JSONDecodeError, RecursionError) as error:
        raise InvalidRequest() from error
    if not isinstance(request, dict) or set(request) - {"question", "messages", "pending"}:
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
    return {"question": request["question"], "messages": messages, "pending": pending}


def load_runtime(root, load_indexes=True):
    directory = Path(root).resolve(strict=True)
    if not directory.is_dir():
        raise OSError()
    for relative in ("graph.py", "main.py", "config.py",
                     "storage/hierarchical/docstore.json", "storage/knowledge_graph/docstore.json"):
        if not (directory / relative).is_file():
            raise OSError()
        with (directory / relative).open("rb") as source:
            source.read(1)
    os.chdir(directory)
    sys.path.insert(0, str(directory))
    main_module = importlib.import_module("main")
    graph_module = importlib.import_module("graph")
    config_module = importlib.import_module("config")
    message_module = importlib.import_module("langchain_core.messages")
    if not config_module.OPENAI_API_KEY.strip() or not config_module.OPENAI_API_BASE.strip():
        raise OSError()
    if graph_module.MAX_CLARIFICATION_ROUNDS != MAXIMUM_CLARIFICATION_ROUNDS:
        raise OSError()
    if load_indexes:
        main_module.load_retrievers()
    return graph_module, message_module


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


def execute_turn(request, runtime, emit):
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

    for chunk in graph_module.graph.stream(inputs, config, stream_mode="messages", version="v2"):
        if not isinstance(chunk, dict) or chunk.get("type") != "messages":
            continue
        message, metadata = chunk["data"]
        if metadata.get("langgraph_node") != graph_module.ANSWER_GENERATOR:
            continue
        text = graph_module.message_text(message)
        if text:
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


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rag-root", required=True)
    parser.add_argument("--check", action="store_true")
    options = parser.parse_args(arguments)
    sys.dont_write_bytecode = True
    output = sys.stdout
    emit = lambda value: write_event(output, value)
    try:
        request = None if options.check else read_request(sys.stdin.buffer)
    except InvalidRequest:
        emit({"error": "RAG_INVALID_REQUEST"})
        return 1
    logging.disable(logging.CRITICAL)
    with open(os.devnull, "w", encoding="utf-8") as discard, redirect_stdout(discard), redirect_stderr(discard):
        try:
            runtime = load_runtime(options.rag_root, load_indexes=not options.check)
        except (Exception, SystemExit):
            emit({"error": "RAG_UNAVAILABLE"})
            return 1
        if options.check:
            emit({"ready": True})
            return 0
        try:
            execute_turn(request, runtime, emit)
        except BrokenPipeError:
            return 1
        except (Exception, SystemExit):
            emit({"error": "RAG_FAILED"})
            return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
