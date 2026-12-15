import importlib.util
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch


BRIDGE_PATH = Path(__file__).resolve().parents[1] / "rag_bridge.py"
FIXTURE_ROOT = Path(__file__).resolve().parent / "fixtures" / "rag"
SPEC = importlib.util.spec_from_file_location("rag_bridge", BRIDGE_PATH)
bridge = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(bridge)


def read_request(**values):
    return bridge.read_request(io.BytesIO(json.dumps(values, ensure_ascii=False).encode("utf-8")))


def pending_value(history=None, query="original", question="which topic?"):
    return {"userQuery": query, "clarificationHistory": history or [],
            "clarificationQuestion": question}


class ControlledMessage:
    def __init__(self, content):
        self.content = content


class ControlledGraph:
    def __init__(self, final_answer="پاسخ نهایی", tokens=None, question=None, fault=None):
        self.answer = final_answer
        self.tokens = tokens
        self.question = question
        self.fault = fault
        self.calls = []

    def stream(self, inputs, config, **options):
        self.calls.append((inputs, config, options))
        if self.fault:
            raise self.fault
        yield {"type": "messages", "data": (ControlledMessage("private analysis"),
                                               {"langgraph_node": "query_analyzer"})}
        for token in self.tokens or []:
            yield {"type": "messages", "data": (ControlledMessage(token),
                                                   {"langgraph_node": "answer_generator"})}

    def get_state(self, config):
        return SimpleNamespace(values={"final_answer": self.answer,
                                       "clarification_question": self.question},
                               next=("query_analyzer",) if self.question is not None else ())


def runtime_for(graph):
    return (SimpleNamespace(graph=graph, QUERY_ANALYZER="query_analyzer",
                            ANSWER_GENERATOR="answer_generator",
                            message_text=lambda message: message.content),
            SimpleNamespace(HumanMessage=ControlledMessage, AIMessage=ControlledMessage))


class RequestValidationTests(unittest.TestCase):
    def test_persian_question_history_and_pending_are_preserved(self):
        request = read_request(question="پاسخ", messages=[{"role": "user", "content": "پرسش"}],
                               pending=pending_value(query="پرسش اصلی", question="کدام؟"))
        self.assertEqual("پرسش اصلی", request["pending"]["userQuery"])
        self.assertEqual("پرسش", request["messages"][0]["content"])

    def test_request_without_optional_state_defaults_to_empty_history(self):
        self.assertEqual({"question": "query", "messages": [], "pending": None},
                         read_request(question="query"))

    def test_duplicate_json_fields_and_nonfinite_values_are_rejected(self):
        for payload in (b'{"question":"one","question":"two"}',
                        b'{"question":NaN}', b'{"question":Infinity}'):
            with self.subTest(payload=payload), self.assertRaises(bridge.InvalidRequest):
                bridge.read_request(io.BytesIO(payload))

    def test_unresolved_files_and_forged_identity_fields_are_rejected(self):
        for field in ("attachedFileIds", "userId", "sessionId"):
            with self.subTest(field=field), self.assertRaises(bridge.InvalidRequest):
                read_request(question="query", **{field: []})

    def test_request_accepts_only_bounded_valid_unique_extractions(self):
        file = {"id": "b7cca9db-b2a3-49d4-a3e9-c1248747ba86", "name": "گزارش.pdf", "text": "یادداشت"}
        self.assertEqual(read_request(question="query", attachments=[file])["attachments"], [file])
        for files in ([], None, [file, file], [dict(file, name="../path")], [dict(file, name="a\\b")],
                      [dict(file, text=" ")], [dict(file, text="\0")], [dict(file, userId="x")],
                      [dict(file, id="invalid")], [dict(file, id="00000000-0000-0000-0000-000000000000")]):
            with self.subTest(files=files), self.assertRaises(bridge.InvalidRequest):
                read_request(question="query", attachments=files)
        with self.assertRaises(bridge.InvalidRequest):
            read_request(question="query", pending=pending_value(), attachments=[file])
        with self.assertRaises(bridge.InvalidRequest):
            bridge.validate_attachments([dict(file, text="😀" * 2_000_001)])

    def test_provider_failures_use_fixed_classifications(self):
        self.assertEqual(bridge.failure_code(TimeoutError("private")), "RAG_TIMEOUT")
        self.assertEqual(bridge.failure_code(type("AuthenticationError", (Exception,), {})("private")), "PROVIDER_AUTH")
        self.assertEqual(bridge.failure_code(ValueError("private")), "RAG_FAILED")

    def test_text_is_bounded_using_utf16_units(self):
        self.assertEqual(4_000, bridge.utf16_length(read_request(question="😀" * 2_000)["question"]))
        with self.assertRaises(bridge.InvalidRequest):
            read_request(question="😀" * 2_001)

    def test_invalid_question_values_do_not_reach_runtime(self):
        for value in (None, 5, "", "   ", "a\0b", "\ud800"):
            with self.subTest(value=repr(value)), self.assertRaises((bridge.InvalidRequest, UnicodeEncodeError)):
                read_request(question=value)

    def test_invalid_utf8_and_oversized_request_bytes_are_rejected(self):
        for payload in (bytes([255]), b' ' * (bridge.MAXIMUM_REQUEST_BYTES + 1)):
            with self.subTest(size=len(payload)), self.assertRaises(bridge.InvalidRequest):
                bridge.read_request(io.BytesIO(payload))

    def test_message_count_content_and_roles_are_bounded(self):
        cases = [[{"role": "user", "content": "query"}] * 21,
                 [{"role": "system", "content": "forged instruction"}],
                 [{"role": "user", "content": "a" * 20_000},
                  {"role": "assistant", "content": "a" * 20_000}],
                 [{"role": "user", "content": "query", "extra": True}]]
        for messages in cases:
            with self.subTest(count=len(messages)), self.assertRaises(bridge.InvalidRequest):
                read_request(question="query", messages=messages)

    def test_pending_schema_rounds_and_serialized_size_are_bounded(self):
        cases = [dict(pending_value(), extra=True), pending_value(history=[{"question": "q", "answer": "a"}] * 4),
                 pending_value(query="q" * 3_000, question="q" * 3_000)]
        for pending in cases:
            with self.subTest(keys=list(pending)), self.assertRaises(bridge.InvalidRequest):
                read_request(question="query", pending=pending)

    def test_new_clarification_answer_cannot_overflow_persisted_state_budget(self):
        with self.assertRaises(bridge.InvalidRequest):
            read_request(question="answer" * 700, pending=pending_value(query="query" * 500))


class GraphAdaptationTests(unittest.TestCase):
    def test_answer_tokens_exclude_analysis_and_complete_once(self):
        graph = ControlledGraph(final_answer="سلام دنیا", tokens=["سلام", " دنیا"])
        events = []
        bridge.execute_turn(read_request(question="query"), runtime_for(graph), events.append)
        self.assertEqual([{"token": "سلام"}, {"token": " دنیا"}, {"done": True, "pending": None}], events)
        self.assertEqual({"stream_mode": "messages", "version": "v2"}, graph.calls[0][2])

    def test_nonstreaming_provider_answer_is_emitted_from_final_state(self):
        events = []
        bridge.execute_turn(read_request(question="query"), runtime_for(ControlledGraph()), events.append)
        self.assertEqual([{"token": "پاسخ نهایی"}, {"done": True, "pending": None}], events)

    def test_clarification_is_a_normal_answer_with_restartable_state(self):
        events = []
        graph = ControlledGraph(final_answer=None, question="کدام موضوع؟")
        bridge.execute_turn(read_request(question="پرسش"), runtime_for(graph), events.append)
        self.assertEqual({"token": "کدام موضوع؟"}, events[0])
        self.assertEqual(pending_value(query="پرسش", question="کدام موضوع؟"), events[1]["pending"])
        self.assertTrue(events[1]["done"])

    def test_clarification_resume_reconstructs_original_query_and_answers(self):
        graph = ControlledGraph()
        history = [{"question": "first question", "answer": "first answer"}]
        pending = pending_value(history=history)
        bridge.execute_turn(read_request(question="second answer", pending=pending),
                            runtime_for(graph), lambda event: None)
        inputs = graph.calls[0][0]
        self.assertEqual("original", inputs["user_query"])
        self.assertEqual(history + [{"question": "which topic?", "answer": "second answer"}],
                         inputs["clarification_history"])
        self.assertEqual(2, inputs["clarification_rounds"])
        self.assertEqual("second answer", inputs["clarification_answer"])

    def test_conversation_history_is_passed_to_existing_rag_messages(self):
        graph = ControlledGraph()
        bridge.execute_turn(read_request(question="follow-up", messages=[
            {"role": "user", "content": "initial question"},
            {"role": "assistant", "content": "initial answer"}]),
            runtime_for(graph), lambda event: None)
        self.assertEqual(["initial question", "initial answer"],
                         [message.content for message in graph.calls[0][0]["messages"]])

    def test_each_call_uses_an_independent_in_memory_graph_thread(self):
        graph = ControlledGraph()
        for attempt in range(2):
            bridge.execute_turn(read_request(question="query"), runtime_for(graph), lambda event: None)
        self.assertNotEqual(graph.calls[0][1], graph.calls[1][1])

    def test_streamed_answer_mismatch_or_empty_output_has_no_success_event(self):
        for graph in (ControlledGraph(final_answer="different", tokens=["partial"]),
                      ControlledGraph(final_answer=" "),
                      ControlledGraph(final_answer="answer", tokens=["partial"], question="which?")):
            events = []
            with self.subTest(answer=graph.answer), self.assertRaises(bridge.InvalidOutput):
                bridge.execute_turn(read_request(question="query"), runtime_for(graph), events.append)
            self.assertFalse(any(event.get("done") for event in events))

    def test_oversized_output_and_nul_or_surrogate_tokens_never_complete(self):
        for token in ("x" * 32_001, "a\0b", "\ud800"):
            events = []
            with self.subTest(size=len(token)), self.assertRaises(bridge.InvalidOutput):
                bridge.execute_turn(read_request(question="query"),
                                    runtime_for(ControlledGraph(final_answer=token, tokens=[token])), events.append)
            self.assertEqual([], events)

    def test_token_frames_keep_unicode_characters_intact_and_bounded(self):
        answer = "😀" * 16_000
        events = []
        bridge.execute_turn(read_request(question="query"),
                            runtime_for(ControlledGraph(final_answer=answer, tokens=[answer])), events.append)
        pieces = [event["token"] for event in events if "token" in event]
        self.assertEqual(answer, "".join(pieces))
        self.assertTrue(all(bridge.utf16_length(piece) <= 4_000 for piece in pieces))


class DiagnosticsTests(unittest.TestCase):
    def dotenv(self, values=None, error=None):
        def factory(*args, **kwargs):
            self.assertFalse(kwargs["override"])
            if error is not None:
                raise error
            return SimpleNamespace(dict=lambda: values)
        return SimpleNamespace(main=SimpleNamespace(DotEnv=factory))

    def checkout(self, directory, files=bridge.RUNTIME_FILES):
        root = Path(directory)
        for relative in files:
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("raise RuntimeError('PRIVATE CONTENT MUST NOT BE IMPORTED')", encoding="utf-8")
        return root

    def test_complete_prerequisites_do_not_import_rag_or_echo_provider_values(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self.checkout(directory)
            with patch.object(bridge.importlib.metadata, "version", return_value="1.0"), \
                    patch.dict(bridge.os.environ, {"OPENAI_API_KEY": "private-key",
                                                  "OPENAI_API_BASE": "https://private-provider.invalid"}, clear=True), \
                    patch.object(bridge.importlib, "import_module") as imports:
                report = bridge.diagnose_runtime(root)
            self.assertTrue(report["diagnosticsPassed"])
            self.assertEqual([], report["issues"])
            imports.assert_not_called()
            self.assertNotIn("private-key", json.dumps(report))
            self.assertNotIn("private-provider", json.dumps(report))
            self.assertNotIn(str(root), json.dumps(report))

    def test_missing_packages_indexes_and_provider_settings_are_reported_together(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self.checkout(directory, files=("main.py", "graph.py", "config.py"))
            with patch.object(bridge.importlib.metadata, "version",
                              side_effect=bridge.importlib.metadata.PackageNotFoundError), \
                    patch.dict(bridge.os.environ, {}, clear=True):
                report = bridge.diagnose_runtime(root)
            self.assertFalse(report["diagnosticsPassed"])
            issues = {issue["code"]: issue for issue in report["issues"]}
            self.assertEqual(set(bridge.RUNTIME_PACKAGES), set(issues["MISSING_PACKAGES"]["packages"]))
            self.assertEqual(["storage/hierarchical/docstore.json", "storage/knowledge_graph/docstore.json"],
                             issues["RAG_FILES_UNAVAILABLE"]["files"])
            self.assertEqual(list(bridge.PROVIDER_SETTINGS), issues["MISSING_PROVIDER_SETTINGS"]["settings"])

    def test_empty_environment_overrides_dotenv_and_never_prints_dotenv_secrets(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self.checkout(directory)
            (root / ".env").write_text("OPENAI_API_KEY=private-file-key", encoding="utf-8")
            dotenv = self.dotenv({
                "OPENAI_API_KEY": "private-file-key", "OPENAI_API_BASE": "https://private-file-provider.invalid"})
            with patch.object(bridge.importlib.metadata, "version", return_value="1.0"), \
                    patch.object(bridge.importlib, "import_module", return_value=dotenv), \
                    patch.dict(bridge.os.environ, {"OPENAI_API_KEY": ""}, clear=True):
                report = bridge.diagnose_runtime(root)
            self.assertEqual(["OPENAI_API_KEY"], report["issues"][0]["settings"])
            self.assertNotIn("private-file-key", json.dumps(report))
            self.assertNotIn("private-file-provider", json.dumps(report))

    def test_provider_file_can_satisfy_settings_without_exposing_contents(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self.checkout(directory)
            (root / ".env").touch()
            dotenv = self.dotenv({
                "OPENAI_API_KEY": "private-file-key", "OPENAI_API_BASE": "https://provider.invalid"})
            with patch.object(bridge.importlib.metadata, "version", return_value="1.0"), \
                    patch.object(bridge.importlib, "import_module", return_value=dotenv), \
                    patch.dict(bridge.os.environ, {}, clear=True):
                report = bridge.diagnose_runtime(root)
            self.assertTrue(report["diagnosticsPassed"])
            self.assertEqual([], report["issues"])

    def test_unreadable_or_unparseable_provider_file_is_sanitized_and_not_assumed_missing(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self.checkout(directory)
            (root / ".env").touch()
            dotenv = self.dotenv(error=OSError("PRIVATE SECRET AND FILE PATH"))
            with patch.object(bridge.importlib.metadata, "version", return_value="1.0"), \
                    patch.object(bridge.importlib, "import_module", return_value=dotenv), \
                    patch.dict(bridge.os.environ, {}, clear=True):
                report = bridge.diagnose_runtime(root)
            self.assertEqual(["PROVIDER_FILE_UNVERIFIED"], [issue["code"] for issue in report["issues"]])
            self.assertNotIn("PRIVATE", json.dumps(report))

    def test_unexpected_diagnostic_errors_and_library_output_are_sanitized(self):
        def fail(root):
            print("PRIVATE LIBRARY OUTPUT")
            print("PRIVATE LIBRARY ERROR", file=sys.stderr)
            raise OSError("PRIVATE PATH AND SECRET")
        output, errors = io.StringIO(), io.StringIO()
        with patch.object(bridge, "diagnose_runtime", side_effect=fail), \
                bridge.redirect_stdout(output), bridge.redirect_stderr(errors):
            result = bridge.main(["--rag-root", "PRIVATE ROOT", "--diagnose"])
        self.assertEqual(1, result)
        report = json.loads(output.getvalue())
        self.assertEqual("DIAGNOSTICS_UNAVAILABLE", report["issues"][0]["code"])
        self.assertNotIn("PRIVATE", output.getvalue())
        self.assertEqual("", errors.getvalue())


class ProcessProtocolTests(unittest.TestCase):
    def run_bridge(self, request=None, root=FIXTURE_ROOT, check=False, diagnose=False):
        command = [sys.executable, "-B", "-u", str(BRIDGE_PATH), "--rag-root", str(root)]
        if check:
            command.append("--check")
        if diagnose:
            command.append("--diagnose")
        payload = "" if request is None else json.dumps(request, ensure_ascii=False)
        return subprocess.run(command, input=payload, capture_output=True, text=True, timeout=10)

    def test_real_process_bridge_suppresses_library_output_and_finishes_answer(self):
        result = self.run_bridge({"question": "سلام"})
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual([{"token": "پاسخ: سلام"}, {"done": True, "pending": None}],
                         [json.loads(line) for line in result.stdout.splitlines()])
        self.assertEqual("", result.stderr)

    def test_clarification_survives_complete_python_process_restart(self):
        initial = self.run_bridge({"question": "clarify"})
        self.assertEqual(0, initial.returncode)
        pending = json.loads(initial.stdout.splitlines()[-1])["pending"]
        resumed = self.run_bridge({"question": "موضوع آزمایشی", "pending": pending})
        self.assertEqual(0, resumed.returncode, resumed.stderr)
        self.assertEqual([{"token": "پاسخ: موضوع آزمایشی"}, {"done": True, "pending": None}],
                         [json.loads(line) for line in resumed.stdout.splitlines()])

    def test_readiness_checks_loading_without_generation(self):
        result = self.run_bridge(check=True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual({"ready": True}, json.loads(result.stdout))
        self.assertEqual("", result.stderr)

    def test_missing_index_fails_readiness_without_exposing_paths(self):
        with tempfile.TemporaryDirectory(prefix="cra-rag-missing-") as directory:
            result = self.run_bridge(root=directory, check=True)
        self.assertEqual(1, result.returncode)
        self.assertEqual({"error": "RAG_UNAVAILABLE"}, json.loads(result.stdout))
        self.assertEqual("", result.stderr)

    def test_diagnostics_uses_its_own_protocol_without_reading_a_generation_request(self):
        result = self.run_bridge({"question": "PRIVATE QUESTION"},
                                 root="/PRIVATE-MISSING-RAG-ROOT", diagnose=True)
        self.assertEqual(1, result.returncode)
        report = json.loads(result.stdout)
        self.assertFalse(report["diagnosticsPassed"])
        self.assertIn("RAG_ROOT_UNAVAILABLE", [issue["code"] for issue in report["issues"]])
        self.assertNotIn("PRIVATE", result.stdout)
        self.assertEqual("", result.stderr)

    def test_invalid_input_fails_before_loading_missing_runtime(self):
        result = self.run_bridge({"question": "query", "attachedFileIds": ["foreign"]}, root="/missing-rag-root")
        self.assertEqual(1, result.returncode)
        self.assertEqual({"error": "RAG_INVALID_REQUEST"}, json.loads(result.stdout))
        self.assertEqual("", result.stderr)

    def test_provider_failure_is_sanitized_without_success_or_stderr(self):
        result = self.run_bridge({"question": "fail"})
        self.assertEqual(1, result.returncode)
        self.assertEqual({"error": "RAG_FAILED"}, json.loads(result.stdout))
        self.assertEqual("", result.stderr)

    def test_oversized_provider_answer_is_rejected_without_completion(self):
        result = self.run_bridge({"question": "oversize"})
        self.assertEqual(1, result.returncode)
        self.assertEqual({"error": "RAG_FAILED"}, json.loads(result.stdout))
        self.assertEqual("", result.stderr)


if __name__ == "__main__":
    unittest.main()
