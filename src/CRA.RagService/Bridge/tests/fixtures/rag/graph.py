from types import SimpleNamespace


MAX_CLARIFICATION_ROUNDS = 4
QUERY_ANALYZER = "query_analyzer"
ANSWER_GENERATOR = "answer_generator"


def message_text(message):
    return message.content


class ControlledGraph:
    def stream(self, inputs, config, **options):
        print("PRIVATE PROMPT MUST NOT REACH THE PIPE")
        query = inputs["user_query"]
        if query == "fail":
            raise RuntimeError("PRIVATE MODEL RESPONSE MUST NOT REACH THE PIPE")
        if query == "clarify" and not inputs["clarification_history"]:
            self.snapshot = SimpleNamespace(values={"clarification_question": "کدام موضوع؟"},
                                            next=(QUERY_ANALYZER,))
            return
        if query == "clarify":
            answer = "پاسخ: " + inputs["clarification_history"][-1]["answer"]
        elif query == "history":
            answer = " | ".join(message.content for message in inputs["messages"])
        elif query == "oversize":
            answer = "x" * 32_001
        else:
            answer = "پاسخ: " + query
        self.snapshot = SimpleNamespace(values={"final_answer": answer}, next=())
        yield {"type": "messages", "data": (SimpleNamespace(content="hidden analysis"),
                                               {"langgraph_node": QUERY_ANALYZER})}
        yield {"type": "messages", "data": (SimpleNamespace(content=answer),
                                               {"langgraph_node": ANSWER_GENERATOR})}

    def get_state(self, config):
        return self.snapshot


graph = ControlledGraph()
