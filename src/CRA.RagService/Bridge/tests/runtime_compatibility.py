"""Exercise the frozen graph with locked dependencies and controlled model/retrievers."""

import hashlib
import importlib.util
import os
from pathlib import Path
from types import SimpleNamespace
import sys
import unittest


os.environ.setdefault("OPENAI_API_KEY", "controlled-runtime-test-key")
os.environ.setdefault("OPENAI_API_BASE", "https://model.example.test")
os.environ["LANGSMITH_API_KEY"] = ""
os.environ["LANGSMITH_TRACING"] = "false"
ROOT = Path(os.environ["RAG_SOURCE_ROOT"]).resolve(strict=True)
sys.path.insert(0, str(ROOT))

from langchain_core.language_models.chat_models import BaseChatModel
from langchain_core.messages import AIMessage, AIMessageChunk
from langchain_core.outputs import ChatGeneration, ChatGenerationChunk, ChatResult
from langchain_core.runnables import RunnableLambda

import graph
import langchain_core.messages as message_types
from nodes import answer_generator, brief_generator, clarification, query_analyzer
import prompts
from retrieval import hierarchical, knowledge_graph


SPEC = importlib.util.spec_from_file_location("rag_bridge", Path(__file__).resolve().parents[1] / "rag_bridge.py")
bridge = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(bridge)


class ControlledChatModel(BaseChatModel):
    @property
    def _llm_type(self):
        return "controlled-runtime-test"

    def _generate(self, messages, stop=None, run_manager=None, **kwargs):
        return ChatResult(generations=[ChatGeneration(message=AIMessage(content="پاسخ آزمایشی"))])

    def _stream(self, messages, stop=None, run_manager=None, **kwargs):
        for text in ("پاسخ", " آزمایشی"):
            yield ChatGenerationChunk(message=AIMessageChunk(content=text))


class ControlledRetriever:
    def __init__(self):
        self.queries = []

    def retrieve(self, query):
        self.queries.append(query)
        return []


class FrozenGraphCompatibility(unittest.TestCase):
    def setUp(self):
        self.source_hashes = {path: hashlib.sha256(path.read_bytes()).digest()
                              for path in ROOT.rglob("*.py")}
        self.briefs = []
        self.analysis = []
        self.hierarchical = ControlledRetriever()
        self.knowledge_graph = ControlledRetriever()
        hierarchical._retriever = self.hierarchical
        knowledge_graph._retriever = self.knowledge_graph
        query_analyzer.query_analysis_chain = RunnableLambda(self.analyze)
        clarification.clarification_chain = RunnableLambda(lambda inputs: SimpleNamespace(
            clarification_question="کدام موضوع؟"))
        brief_generator.brief_generation_chain = RunnableLambda(self.brief)
        answer_generator.answer_generation_chain = prompts.ANSWER_GENERATION_PROMPT | ControlledChatModel()
        self.runtime = (graph, message_types)

    def tearDown(self):
        self.assertEqual(self.source_hashes, {path: hashlib.sha256(path.read_bytes()).digest()
                                             for path in ROOT.rglob("*.py")})

    def analyze(self, inputs):
        self.analysis.append(inputs)
        return SimpleNamespace(query_analysis="Controlled analysis",
                               needs_clarification=inputs["user_query"] == "clarify")

    def brief(self, inputs):
        self.briefs.append(inputs)
        return SimpleNamespace(content="Controlled brief")

    def turn(self, question, pending=None, messages=None):
        request = {"question": question, "pending": pending, "messages": messages or []}
        events = []
        bridge.execute_turn(request, self.runtime, events.append)
        return events

    def test_real_graph_v2_streams_answer_only_and_runs_both_retrievers(self):
        events = self.turn("پرسش روشن")
        self.assertEqual([{"token": "پاسخ"}, {"token": " آزمایشی"},
                          {"done": True, "pending": None}], events)
        self.assertEqual(["پرسش روشن\n\nControlled brief"], self.hierarchical.queries)
        self.assertEqual(self.hierarchical.queries, self.knowledge_graph.queries)
        self.assertEqual(1, len(self.briefs))

    def test_real_clarification_pause_and_four_round_cap_survive_new_threads(self):
        events = self.turn("clarify")
        pending = events[-1]["pending"]
        self.assertEqual({"token": "کدام موضوع؟"}, events[0])
        self.assertEqual([], pending["clarificationHistory"])
        for round_number in range(1, 4):
            events = self.turn(f"answer {round_number}", pending=pending)
            pending = events[-1]["pending"]
            self.assertEqual(round_number, len(pending["clarificationHistory"]))
            self.assertEqual("clarify", pending["userQuery"])
        events = self.turn("answer 4", pending=pending)
        self.assertEqual({"done": True, "pending": None}, events[-1])
        self.assertEqual("پاسخ آزمایشی", "".join(event.get("token", "") for event in events))
        self.assertEqual(1, len(self.hierarchical.queries))
        self.assertIn("answer 4", self.analysis[-1]["clarification_history"])

    def test_real_brief_receives_previous_user_and_assistant_messages(self):
        self.turn("follow-up", messages=[{"role": "user", "content": "پرسش قبلی"},
                                         {"role": "assistant", "content": "پاسخ قبلی"}])
        messages = self.briefs[0]["messages"]
        self.assertIsInstance(messages[0], message_types.HumanMessage)
        self.assertIsInstance(messages[1], message_types.AIMessage)
        self.assertEqual(["پرسش قبلی", "پاسخ قبلی"], [message.content for message in messages])


if __name__ == "__main__":
    unittest.main()
